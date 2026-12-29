using System.Net;
using System.Text.RegularExpressions;

namespace Nwzl.Core.Sources;

/// <summary>
/// Download source for direct http:// and https:// URLs (e.g. URLs obtained from OpenList, AList, or other tools).
/// Probes metadata with HTTP HEAD (size, Accept-Ranges, Content-Disposition) and falls back to a 1-byte Range GET
/// when HEAD is rejected (403/405/501) or omits Content-Length.
/// </summary>
public sealed class DirectHttpDownloadSource : IDownloadSource, IDisposable
{
    public const string SourceName = "direct";
    public const string SourceKind = "direct";

    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/117.0.0.0 Safari/537.36";

    private static readonly Regex Rfc5987FileNameRegex = new(
        @"filename\*\s*=\s*(?<charset>[A-Za-z0-9\-_]+)?'[^']*'(?<value>[^;\r\n]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex PlainFileNameRegex = new(
        @"filename\s*=\s*(?:""(?<quoted>[^""]+)""|(?<unquoted>[^;\r\n]+))",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(200));

    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly TimeSpan _timeout;

    public string Name => SourceName;
    public string Kind => SourceKind;

    public DirectHttpDownloadSource(HttpClient? httpClient = null, TimeSpan? timeout = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        if (httpClient is null)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = _timeout,
            };
            _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            _ownsClient = true;
        }
        else
        {
            _http = httpClient;
            _ownsClient = false;
        }
    }

    public bool CanHandle(string input) => TryParseHttpUri(input, out _);

    public async Task<ResolvedDownload> ResolveAsync(SourceItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        string rawUrl = !string.IsNullOrWhiteSpace(item.RawInput) ? item.RawInput.Trim() : item.Id.Trim();
        if (!TryParseHttpUri(rawUrl, out var uri))
            throw new ArgumentException("DirectHttpDownloadSource only supports http:// and https:// URLs.", nameof(item));

        long size = 0;
        bool supportsRange = false;
        string fileName = "";
        Uri finalUri = uri;
        bool needFallbackRangeProbe = false;
        bool headSucceeded = false;

        using (var headReq = BuildRequest(HttpMethod.Head, uri))
        using (var headCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            headCts.CancelAfter(_timeout);
            using var headResp = await SendProbeAsync(headReq, rawUrl, headCts.Token, ct).ConfigureAwait(false);
            int code = (int)headResp.StatusCode;
            finalUri = headResp.RequestMessage?.RequestUri ?? uri;

            if (headResp.IsSuccessStatusCode)
            {
                headSucceeded = true;
                if (headResp.Content.Headers.ContentLength is long cl && cl >= 0)
                    size = cl;
                else
                    needFallbackRangeProbe = true;

                supportsRange = HasByteRangeSupport(headResp);
                fileName = ExtractContentDispositionFileName(headResp);
            }
            else if (code is 403 or 405 or 501)
            {
                needFallbackRangeProbe = true;
            }
            else
            {
                throw new HttpRequestException(
                    $"HEAD probe failed with HTTP {code} for {SourceHelpers.MaskUrl(rawUrl)}",
                    null,
                    headResp.StatusCode);
            }
        }

        if (needFallbackRangeProbe)
        {
            using var getReq = BuildRequest(HttpMethod.Get, uri);
            getReq.Headers.TryAddWithoutValidation("Range", "bytes=0-0");
            using var getCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            getCts.CancelAfter(_timeout);
            using var getResp = await SendProbeAsync(getReq, rawUrl, getCts.Token, ct).ConfigureAwait(false);
            int code = (int)getResp.StatusCode;
            finalUri = getResp.RequestMessage?.RequestUri ?? finalUri;

            if (code == 206)
            {
                supportsRange = true;
                if (getResp.Content.Headers.ContentRange?.Length is long total && total >= 0)
                    size = total;
                if (fileName.Length == 0)
                    fileName = ExtractContentDispositionFileName(getResp);
            }
            else if (code == 200)
            {
                supportsRange = HasByteRangeSupport(getResp);
                if (size <= 0 && getResp.Content.Headers.ContentLength is long cl && cl >= 0)
                    size = cl;
                if (fileName.Length == 0)
                    fileName = ExtractContentDispositionFileName(getResp);
            }
            else if (!headSucceeded)
            {
                throw new HttpRequestException(
                    $"HTTP probe failed with HTTP {code} for {SourceHelpers.MaskUrl(rawUrl)}",
                    null,
                    getResp.StatusCode);
            }
        }

        if (size <= 0 && item.Size > 0)
            size = item.Size;

        if (fileName.Length == 0)
            fileName = SourceHelpers.SanitizeFileName(item.Name);
        if (fileName.Length == 0)
            fileName = SourceHelpers.FileNameFromUrl(finalUri.ToString());
        if (fileName.Length == 0)
            fileName = "download";

        return new ResolvedDownload(
            Url: rawUrl,
            FileName: fileName,
            Size: size,
            Headers: null,
            SupportsRange: supportsRange);
    }

    public async Task<ResolvedDownload?> RefreshAsync(
        SourceItem item, ResolvedDownload previous, CancellationToken ct = default)
    {
        try
        {
            return await ResolveAsync(item, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_ownsClient) _http.Dispose();
    }

    private HttpRequestMessage BuildRequest(HttpMethod method, Uri uri)
    {
        var req = new HttpRequestMessage(method, uri);
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
            req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
        req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        return req;
    }

    private async Task<HttpResponseMessage> SendProbeAsync(
        HttpRequestMessage req, string rawUrl, CancellationToken probeCt, CancellationToken callerCt)
    {
        try
        {
            return await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, probeCt)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!callerCt.IsCancellationRequested)
        {
            throw new TimeoutException($"HTTP probe timed out after {(int)_timeout.TotalSeconds}s for {SourceHelpers.MaskUrl(rawUrl)}");
        }
        catch (HttpRequestException ex)
        {
            throw new HttpRequestException(
                $"HTTP probe error for {SourceHelpers.MaskUrl(rawUrl)}: {SourceHelpers.MaskSecrets(ex.Message)}",
                null,
                ex.StatusCode);
        }
    }

    private static bool TryParseHttpUri(string? input, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(input)) return false;
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var parsed)) return false;
        if (!parsed.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !parsed.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrWhiteSpace(parsed.Host)) return false;
        uri = parsed;
        return true;
    }

    private static bool HasByteRangeSupport(HttpResponseMessage resp)
    {
        foreach (string v in resp.Headers.AcceptRanges)
        {
            if (string.Equals(v.Trim(), "bytes", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static string ExtractContentDispositionFileName(HttpResponseMessage resp)
    {
        var cd = resp.Content.Headers.ContentDisposition;
        if (cd is not null)
        {
            string star = SourceHelpers.SanitizeFileName(cd.FileNameStar);
            if (star.Length > 0) return star;

            string plain = SourceHelpers.SanitizeFileName(cd.FileName);
            if (plain.Length > 0) return plain;
        }

        if (resp.Content.Headers.TryGetValues("Content-Disposition", out var values))
        {
            foreach (string rawHeader in values)
            {
                string parsed = ParseContentDispositionRaw(rawHeader);
                if (parsed.Length > 0) return parsed;
            }
        }
        return "";
    }

    private static string ParseContentDispositionRaw(string header)
    {
        if (string.IsNullOrWhiteSpace(header)) return "";
        try
        {
            var mStar = Rfc5987FileNameRegex.Match(header);
            if (mStar.Success)
            {
                string rawVal = mStar.Groups["value"].Value.Trim().Trim('"');
                string decoded = Uri.UnescapeDataString(rawVal);
                string clean = SourceHelpers.SanitizeFileName(decoded);
                if (clean.Length > 0) return clean;
            }

            var mPlain = PlainFileNameRegex.Match(header);
            if (mPlain.Success)
            {
                string rawVal = mPlain.Groups["quoted"].Success
                    ? mPlain.Groups["quoted"].Value
                    : mPlain.Groups["unquoted"].Value;
                string clean = SourceHelpers.SanitizeFileName(rawVal);
                if (clean.Length > 0) return clean;
            }
        }
        catch (RegexMatchTimeoutException) { }
        catch (UriFormatException) { }
        return "";
    }
}
