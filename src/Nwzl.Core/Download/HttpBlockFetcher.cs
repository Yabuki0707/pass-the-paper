using System.Net;
using Nwzl.Core.Lanes;

namespace Nwzl.Core.Download;

/// <summary>
/// HTTP Range block fetcher (plus single-stream fallback) with one pooled HttpClient per lane.
/// Separates connect/headers timeout from per-ReadAsync idle timeout so slow healthy streams succeed.
/// Classifies HTTP 401 / 403 desc=11 as LinkExpired, 403/429 as Throttled, and 500/502/503/504 as ServerError.
/// </summary>
public sealed class HttpBlockFetcher : IBlockFetcher
{
    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/117.0.0.0 Safari/537.36";

    private readonly Dictionary<string, HttpClient> _clients = new();
    private readonly object _lock = new();
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _headersTimeout;
    private readonly TimeSpan _readTimeout;
    private readonly Func<Lane, HttpMessageHandler>? _handlerFactory;

    public HttpBlockFetcher(
        TimeSpan? connectTimeout = null,
        TimeSpan? readTimeout = null,
        TimeSpan? headersTimeout = null,
        Func<Lane, HttpMessageHandler>? handlerFactory = null)
    {
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(12);
        _readTimeout = readTimeout ?? TimeSpan.FromSeconds(25);
        _headersTimeout = headersTimeout ?? connectTimeout ?? TimeSpan.FromSeconds(20);
        _handlerFactory = handlerFactory;
    }

    private HttpClient ClientFor(Lane lane)
    {
        lock (_lock)
        {
            if (_clients.TryGetValue(lane.Name, out var c)) return c;
            HttpMessageHandler handler = _handlerFactory is not null
                ? _handlerFactory(lane)
                : new SocketsHttpHandler
                {
                    Proxy = lane.Config.Proxy.Length == 0 ? null : new WebProxy(lane.Config.Proxy),
                    UseProxy = lane.Config.Proxy.Length > 0,
                    ConnectTimeout = _connectTimeout,
                    AutomaticDecompression = DecompressionMethods.None,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                    MaxConnectionsPerServer = Math.Max(16, lane.Config.Conns * 4),
                    AllowAutoRedirect = true,
                };
            c = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            _clients[lane.Name] = c;
            return c;
        }
    }

    public Task FetchAsync(string url, Lane lane, long start, long end,
        Action<ReadOnlyMemory<byte>> onChunk, CancellationToken ct)
        => FetchAsync(url, lane, start, end, headers: null, onChunk, ct);

    public async Task FetchAsync(string url, Lane lane, long start, long end,
        IReadOnlyDictionary<string, string>? headers,
        Action<ReadOnlyMemory<byte>> onChunk, CancellationToken ct)
    {
        var client = ClientFor(lane);
        using var req = new HttpRequestMessage(HttpMethod.Get, BuildTargetUrl(url, lane));
        ApplyRequestHeaders(req, headers, setRange: true, start, end);

        using var resp = await SendWithHeadersTimeoutAsync(client, req, ct).ConfigureAwait(false);
        int code = (int)resp.StatusCode;
        if (code == 206)
        {
            var cr = resp.Content.Headers.ContentRange;
            if (cr is null || cr.From != start || cr.To != end)
                throw new FetchException(FetchErrorKind.RangeMismatch, $"Content-Range {cr} != {start}-{end}");

            long expected = end - start + 1;
            var stream = await OpenResponseStreamAsync(resp, ct).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                var buf = new byte[131072];
                long received = 0;
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (received < expected)
                {
                    // Reset per-read idle timeout on every chunk instead of capping the entire block transfer.
                    readCts.CancelAfter(_readTimeout);
                    int n;
                    try
                    {
                        int toRead = (int)Math.Min(buf.Length, expected - received);
                        n = await stream.ReadAsync(buf.AsMemory(0, toRead), readCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new FetchException(FetchErrorKind.Transient, "read idle timeout");
                    }
                    catch (IOException ex)
                    {
                        throw new FetchException(FetchErrorKind.Transient, "stream error: " + ex.Message, ex);
                    }
                    if (n == 0)
                        throw new FetchException(FetchErrorKind.Transient, $"stream ended at {received}/{expected}");
                    onChunk(buf.AsMemory(0, n));
                    received += n;
                }
            }
            return;
        }

        ThrowForHttpError(resp);
    }

    public async Task FetchStreamAsync(string url, Lane lane,
        IReadOnlyDictionary<string, string>? headers,
        Action<ReadOnlyMemory<byte>> onChunk, CancellationToken ct)
    {
        var client = ClientFor(lane);
        using var req = new HttpRequestMessage(HttpMethod.Get, BuildTargetUrl(url, lane));
        ApplyRequestHeaders(req, headers, setRange: false, 0, 0);

        using var resp = await SendWithHeadersTimeoutAsync(client, req, ct).ConfigureAwait(false);
        int code = (int)resp.StatusCode;
        if (code == 206)
        {
            var cr = resp.Content.Headers.ContentRange;
            if (cr is null || cr.From != 0)
                throw new FetchException(FetchErrorKind.RangeMismatch, $"Content-Range {cr} does not start at 0");
        }
        else if (code != 200)
        {
            ThrowForHttpError(resp);
            return;
        }

        var stream = await OpenResponseStreamAsync(resp, ct).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var buf = new byte[131072];
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            while (true)
            {
                readCts.CancelAfter(_readTimeout);
                int n;
                try
                {
                    n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new FetchException(FetchErrorKind.Transient, "read idle timeout");
                }
                catch (IOException ex)
                {
                    throw new FetchException(FetchErrorKind.Transient, "stream error: " + ex.Message, ex);
                }
                if (n == 0) break;
                onChunk(buf.AsMemory(0, n));
            }
        }
    }

    private static string BuildTargetUrl(string url, Lane lane)
        => string.IsNullOrEmpty(lane.Config.UrlPrefix)
            ? url
            : lane.Config.UrlPrefix + Uri.EscapeDataString(url);

    private static void ApplyRequestHeaders(
        HttpRequestMessage req,
        IReadOnlyDictionary<string, string>? headers,
        bool setRange,
        long start,
        long end)
    {
        bool hasUserAgent = false;
        bool hasAcceptEncoding = false;

        if (headers is not null)
        {
            foreach (var kv in headers)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                    continue;
                string key = kv.Key.Trim();
                string value = kv.Value;
                if (ContainsCrLf(key) || ContainsCrLf(value))
                    continue;
                if (key.Equals("Range", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("Host", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                {
                    if (hasUserAgent) continue;
                    if (req.Headers.TryAddWithoutValidation(key, value))
                        hasUserAgent = true;
                    continue;
                }
                if (key.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    if (hasAcceptEncoding) continue;
                    if (req.Headers.TryAddWithoutValidation(key, value))
                        hasAcceptEncoding = true;
                    continue;
                }

                req.Headers.TryAddWithoutValidation(key, value);
            }
        }

        if (setRange)
            req.Headers.TryAddWithoutValidation("Range", $"bytes={start}-{end}");
        if (!hasAcceptEncoding)
            req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        if (!hasUserAgent)
            req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
    }

    private static bool ContainsCrLf(string s)
        => s.IndexOf('\r') >= 0 || s.IndexOf('\n') >= 0;

    private async Task<HttpResponseMessage> SendWithHeadersTimeoutAsync(
        HttpClient client, HttpRequestMessage req, CancellationToken ct)
    {
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(_headersTimeout);
        try
        {
            return await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new FetchException(FetchErrorKind.Transient, "connect/headers timeout");
        }
        catch (HttpRequestException ex)
        {
            throw new FetchException(FetchErrorKind.Transient, "http error: " + ex.Message, ex);
        }
    }

    private async Task<Stream> OpenResponseStreamAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        using var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        openCts.CancelAfter(_headersTimeout);
        try
        {
            return await resp.Content.ReadAsStreamAsync(openCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new FetchException(FetchErrorKind.Transient, "stream open timeout");
        }
    }

    private static void ThrowForHttpError(HttpResponseMessage resp)
    {
        int code = (int)resp.StatusCode;
        string desc = resp.Headers.TryGetValues("x-xos-err-desc", out var dv) ? string.Join(",", dv) : "";
        if (code is 401 or 403)
        {
            // desc=11 indicates an expired signed URL; other 403 responses indicate CDN throttling.
            if (code == 401 || desc == "11")
                throw new FetchException(FetchErrorKind.LinkExpired, $"HTTP {code} desc={desc}");
            throw new FetchException(FetchErrorKind.Throttled, $"HTTP {code} desc={desc}");
        }
        if (code == 429)
            throw new FetchException(FetchErrorKind.Throttled, $"HTTP {code}");
        if (code is 500 or 502 or 503 or 504)
            throw new FetchException(FetchErrorKind.ServerError, $"HTTP {code}");
        if (code == 416)
            throw new FetchException(FetchErrorKind.RangeMismatch, "HTTP 416");
        throw new FetchException(FetchErrorKind.Fatal, $"HTTP {code}");
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var c in _clients.Values) c.Dispose();
            _clients.Clear();
        }
    }
}
