using System.Net;
using Nwzl.Core.Lanes;

namespace Nwzl.Core.Download;

/// <summary>
/// HTTP Range block fetcher with one pooled HttpClient per lane.
/// Separates connect/headers timeout from per-ReadAsync idle timeout so slow healthy streams succeed.
/// Classifies HTTP 401 / 403 desc=11 as LinkExpired, 403/429 as Throttled, and 500/502/503/504 as ServerError.
/// </summary>
public sealed class HttpBlockFetcher : IBlockFetcher
{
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
            c.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/117.0.0.0 Safari/537.36");
            _clients[lane.Name] = c;
            return c;
        }
    }

    public async Task FetchAsync(string url, Lane lane, long start, long end,
        Action<ReadOnlyMemory<byte>> onChunk, CancellationToken ct)
    {
        var client = ClientFor(lane);
        string target = url;
        if (!string.IsNullOrEmpty(lane.Config.UrlPrefix))
            target = lane.Config.UrlPrefix + Uri.EscapeDataString(url);
        using var req = new HttpRequestMessage(HttpMethod.Get, target);
        req.Headers.TryAddWithoutValidation("Range", $"bytes={start}-{end}");
        req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");

        HttpResponseMessage resp;
        using (var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            headerCts.CancelAfter(_headersTimeout);
            try
            {
                resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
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

        using (resp)
        {
            int code = (int)resp.StatusCode;
            if (code == 206)
            {
                var cr = resp.Content.Headers.ContentRange;
                if (cr is null || cr.From != start || cr.To != end)
                    throw new FetchException(FetchErrorKind.RangeMismatch, $"Content-Range {cr} != {start}-{end}");

                long expected = end - start + 1;
                Stream stream;
                using (var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    openCts.CancelAfter(_headersTimeout);
                    try
                    {
                        stream = await resp.Content.ReadAsStreamAsync(openCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new FetchException(FetchErrorKind.Transient, "stream open timeout");
                    }
                }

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
