using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nwzl.Core.PikPak;

public sealed class PikPakClientOptions
{
    public string DeviceId { get; init; } = "";
    public string RefreshToken { get; init; } = "";
    /// <summary>已缓存的 access_token（未过期时可直接使用，省去一次会轮换 refresh_token 的刷新）。</summary>
    public string AccessToken { get; init; } = "";
    public long ExpiresAtMs { get; init; }
    public string ClientId { get; init; } = "YUMx5nI8ZU8Ap8pm";
    public string ClientVersion { get; init; } = "2.0.0";
    public string PackageName { get; init; } = "mypikpak.com";
    public string UserHost { get; init; } = "https://user.mypikpak.com";
    public string ApiHost { get; init; } = "https://api-drive.mypikpak.com";
}

public class PikPakApiException : Exception
{
    public int ErrorCode { get; }
    public string ErrorName { get; }
    public bool IsQuotaExceeded { get; }
    public bool IsCaptchaError => ErrorCode == 9;
    public bool IsAuthError => IsAuthErrorCodeOrMessage(ErrorCode, ErrorName, Message);
    public bool IsFileNotFound => ErrorCode == 5 ||
        string.Equals(ErrorName, "file_not_found", StringComparison.OrdinalIgnoreCase);

    public PikPakApiException(int code, string message, bool quotaExceeded = false, string errorName = "") : base(message)
    {
        ErrorCode = code;
        ErrorName = errorName ?? "";
        IsQuotaExceeded = quotaExceeded;
    }

    public static bool IsAuthErrorCodeOrMessage(int code, string? errorName, string? message)
    {
        if (code is 16 or 4121 or 4122 or 4126) return true;
        return ContainsAuthFailureToken(errorName) || ContainsAuthFailureToken(message);
    }

    private static bool ContainsAuthFailureToken(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return text.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase)
            || text.Contains("invalid refresh token", StringComparison.OrdinalIgnoreCase)
            || text.Contains("invalid_refresh_token", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class PikPakAuthExpiredException : PikPakApiException
{
    public PikPakAuthExpiredException(int code, string message, string errorName = "")
        : base(code, message, quotaExceeded: false, errorName: errorName)
    {
    }
}

public sealed class PikPakQuotaExhaustedException : PikPakApiException
{
    public PikPakQuotaExhaustedException(int code, string message, string errorName = "")
        : base(code, message, quotaExceeded: true, errorName: errorName)
    {
    }
}

public sealed class PikPakFileNotFoundException : PikPakApiException
{
    public PikPakFileNotFoundException(int code, string message, string errorName = "")
        : base(code, message, quotaExceeded: false, errorName: errorName)
    {
    }
}

public sealed record OwnFile(string Id, string Name, long Size, string? WebContentLink);

/// <summary>
/// PikPak 客户端（登录刷新、captcha 签名、share restore、取直链、删自己的副本、配额）。
/// 与 Node 版 pikpak_share_dl.mjs 的接口流程保持一致：先 captcha/init 取 token，再带 X-Captcha-Token 调 API。
/// </summary>
public sealed class PikPakClient
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/117.0.0.0 Safari/537.36";
    private static readonly string[] Salts =
    {
        "C9qPpZLN8ucRTaTiUMWYS9cQvWOE", "+r6CQVxjzJV6LCV", "F", "pFJRC",
        "9WXYIDGrwTCz2OiVlgZa90qpECPD6olt", "/750aCr4lm/Sly/c", "RB+DT/gZCrbV", "",
        "CyLsf7hdkIRxRm215hl", "7xHvLi2tOYP0Y92b", "ZGTXXxu8E/MIWaEDB+Sm/", "1UI3",
        "E7fP5Pfijd+7K+t6Tg/NhuLq0eEUVChpJSkrKxpO", "ihtqpG6FMt65+Xk+tWUH2",
        "NhXXU9rg4XXdzo7u5o",
    };

    private readonly HttpClient _http;
    private readonly PikPakClientOptions _opt;
    private string _captchaToken = "";

    public string AccessToken { get; private set; } = "";
    public string RefreshToken { get; private set; }
    public string UserId { get; private set; } = "";
    public bool LoggedIn { get; private set; }
    public long ExpiresAtMs { get; private set; }

    /// <summary>刷新成功后回调新的 refresh_token（PikPak 会轮换 token，调用方负责写回账号文件）。</summary>
    public Action<string>? OnTokenRefreshed { get; set; }

    public PikPakClient(HttpClient http, PikPakClientOptions options)
    {
        _http = http;
        _opt = options;
        RefreshToken = options.RefreshToken;
        UserId = "";
        if (!string.IsNullOrEmpty(options.AccessToken) && options.ExpiresAtMs > 0 &&
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < options.ExpiresAtMs - 60_000)
        {
            AccessToken = options.AccessToken;
            ExpiresAtMs = options.ExpiresAtMs;
            LoggedIn = true;
        }
    }

    // ---------- 签名 ----------
    public static string CaptchaSign(string clientId, string clientVersion, string packageName, string deviceId, long tsMs)
    {
        string s = clientId + clientVersion + packageName + deviceId + tsMs;
        foreach (var salt in Salts)
            s = Md5Hex(s + salt);
        return "1." + s;
    }

    private static string Md5Hex(string s)
    {
        using var md5 = MD5.Create();
        return Convert.ToHexString(md5.ComputeHash(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    }

    // ---------- 认证 ----------
    public async Task EnsureLoginAsync(CancellationToken ct = default)
    {
        if (LoggedIn) return;
        await RefreshAccessTokenAsync(ct).ConfigureAwait(false);
    }

    private async Task RefreshAccessTokenAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(RefreshToken))
            throw new PikPakAuthExpiredException(4126, "no refresh_token", "invalid_grant");
        var body = new Dictionary<string, object>
        {
            ["client_id"] = _opt.ClientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = RefreshToken,
        };
        var r = await PostAuthAsync("/v1/auth/token", body, ct).ConfigureAwait(false);
        if (!r.TryGetProperty("access_token", out var at) || !r.TryGetProperty("refresh_token", out var rt)
            || string.IsNullOrEmpty(at.GetString()) || string.IsNullOrEmpty(rt.GetString()))
        {
            int errCode = r.TryGetProperty("error_code", out var ec) && ec.ValueKind == JsonValueKind.Number
                ? ec.GetInt32()
                : 0;
            string errName = r.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String
                ? e.GetString() ?? ""
                : "";
            string desc = r.TryGetProperty("error_description", out var d) && d.ValueKind == JsonValueKind.String
                ? d.GetString() ?? ""
                : "";
            string detail = $"{desc} {errName}".Trim();
            string msg = errCode != 0
                ? $"auth failed (error {errCode}): {detail}".Trim()
                : (detail.Length > 0 ? $"auth failed: {detail}" : "auth failed: missing tokens in response");
            throw new PikPakAuthExpiredException(errCode, msg, errName);
        }
        AccessToken = at.GetString()!;
        RefreshToken = rt.GetString()!;
        UserId = r.TryGetProperty("sub", out var sub) ? sub.GetString() ?? "" : "";
        int expiresIn = 7200;
        if (r.TryGetProperty("expires_in", out var ei) && ei.ValueKind == JsonValueKind.Number)
            expiresIn = ei.GetInt32();
        ExpiresAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (expiresIn - 300) * 1000L;
        LoggedIn = true;
        _captchaToken = "";
        OnTokenRefreshed?.Invoke(RefreshToken);
    }

    private async Task<JsonElement> PostAuthAsync(string apiPath, Dictionary<string, object> body, CancellationToken ct)
    {
        string url = $"{_opt.UserHost}{apiPath}?client_id={_opt.ClientId}";
        string jsonBody = JsonSerializer.Serialize(body);
        using var resp = await SendWithRetryAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("X-Client-ID", _opt.ClientId);
            req.Headers.TryAddWithoutValidation("X-Device-ID", _opt.DeviceId);
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            return req;
        }, ct).ConfigureAwait(false);
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseJsonObject(text, (int)resp.StatusCode);
    }

    /// <summary>
    /// Send HTTP request with retry on transient HttpRequestException (e.g. proxy restart).
    /// Always invokes requestFactory to create a fresh HttpRequestMessage for every attempt.
    /// </summary>
    private async Task<HttpResponseMessage> SendWithRetryAsync(Func<HttpRequestMessage> requestFactory, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            using var req = requestFactory();
            try
            {
                return await _http.SendAsync(req, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < 4 && !ct.IsCancellationRequested)
            {
                await Task.Delay(800 * attempt, ct).ConfigureAwait(false);
            }
        }
    }

    private static JsonElement ParseJsonObject(string text, int httpStatus)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new PikPakApiException(httpStatus, $"invalid JSON response (HTTP {httpStatus}): {ex.Message}");
        }
    }

    private static PikPakApiException BuildApiException(JsonElement j)
    {
        int code = j.TryGetProperty("error_code", out var ec) && ec.ValueKind == JsonValueKind.Number
            ? ec.GetInt32()
            : 0;
        string desc = j.TryGetProperty("error_description", out var d) && d.ValueKind == JsonValueKind.String
            ? d.GetString() ?? ""
            : "";
        string err = j.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String
            ? e.GetString() ?? ""
            : "";
        string msg = $"error {code}: {desc} {err}".Trim();
        if (PikPakApiException.IsAuthErrorCodeOrMessage(code, err, desc))
            return new PikPakAuthExpiredException(code, msg, err);
        bool quota = desc.Contains("exceeded the limit", StringComparison.OrdinalIgnoreCase) ||
                     desc.Contains("downstream traffic", StringComparison.OrdinalIgnoreCase) ||
                     err.Contains("exceeded the limit", StringComparison.OrdinalIgnoreCase);
        if (quota)
            return new PikPakQuotaExhaustedException(code, msg, err);
        if (code == 5 || string.Equals(err, "file_not_found", StringComparison.OrdinalIgnoreCase))
            return new PikPakFileNotFoundException(code, msg, err);
        return new PikPakApiException(code, msg, quotaExceeded: false, errorName: err);
    }

    // ---------- captcha ----------
    private async Task EnsureCaptchaAsync(string action, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_captchaToken)) return;
        long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var meta = new Dictionary<string, object>
        {
            ["captcha_sign"] = CaptchaSign(_opt.ClientId, _opt.ClientVersion, _opt.PackageName, _opt.DeviceId, ts),
            ["client_version"] = _opt.ClientVersion,
            ["package_name"] = _opt.PackageName,
            ["timestamp"] = ts.ToString(),
            ["user_id"] = UserId,
        };
        var body = new Dictionary<string, object>
        {
            ["action"] = action,
            ["captcha_token"] = _captchaToken,
            ["client_id"] = _opt.ClientId,
            ["device_id"] = _opt.DeviceId,
            ["meta"] = meta,
            ["redirect_uri"] = "xlaccsdk01://xbase.cloud/callback?state=harbor",
        };
        string url = $"{_opt.UserHost}/v1/shield/captcha/init?client_id={_opt.ClientId}";
        string jsonBody = JsonSerializer.Serialize(body);
        using var resp = await SendWithRetryAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("X-Client-ID", _opt.ClientId);
            req.Headers.TryAddWithoutValidation("X-Device-ID", _opt.DeviceId);
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            return req;
        }, ct).ConfigureAwait(false);
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var j = ParseJsonObject(text, (int)resp.StatusCode);
        if (j.TryGetProperty("error_code", out var ec) && ec.ValueKind == JsonValueKind.Number && ec.GetInt32() != 0)
            throw BuildApiException(j);
        if (!j.TryGetProperty("captcha_token", out var cap) || string.IsNullOrEmpty(cap.GetString()))
            throw new PikPakApiException((int)resp.StatusCode, "captcha/init failed: missing captcha_token");
        _captchaToken = cap.GetString()!;
    }

    // ---------- API ----------
    public async Task<JsonElement> GetJsonAsync(string method, string apiPath, CancellationToken ct = default)
        => await RequestAsync(method, apiPath, null, null, ct).ConfigureAwait(false);

    public async Task<JsonElement> RequestAsync(string method, string apiPath,
        Dictionary<string, string>? query, object? body, CancellationToken ct = default)
    {
        string action = $"{method}:{apiPath}";
        string? jsonBody = body is null ? null : JsonSerializer.Serialize(body);
        for (int attempt = 1; ; attempt++)
        {
            await EnsureCaptchaAsync(action, ct).ConfigureAwait(false);
            string url = _opt.ApiHost + apiPath;
            if (query is not null && query.Count > 0)
                url += "?" + string.Join("&", query.Select(kv =>
                    $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));

            var httpMethod = new HttpMethod(method);
            string captchaSnapshot = _captchaToken;
            string accessSnapshot = AccessToken;
            using var resp = await SendWithRetryAsync(() =>
            {
                var req = new HttpRequestMessage(httpMethod, url);
                req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                req.Headers.TryAddWithoutValidation("X-Client-ID", _opt.ClientId);
                req.Headers.TryAddWithoutValidation("X-Device-ID", _opt.DeviceId);
                req.Headers.TryAddWithoutValidation("X-Captcha-Token", captchaSnapshot);
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + accessSnapshot);
                if (jsonBody is not null)
                    req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                return req;
            }, ct).ConfigureAwait(false);
            string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var j = ParseJsonObject(text, (int)resp.StatusCode);

            if (j.TryGetProperty("error_code", out var ec) && ec.ValueKind == JsonValueKind.Number && ec.GetInt32() != 0)
            {
                int code = ec.GetInt32();
                string err = j.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "";
                string desc = j.TryGetProperty("error_description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";

                // 4126 or invalid_grant means refresh_token itself is revoked; do not retry refresh.
                if (code == 4126 || PikPakApiException.IsAuthErrorCodeOrMessage(0, err, desc))
                    throw BuildApiException(j);

                if (attempt <= 3)
                {
                    if (code == 9) { _captchaToken = ""; continue; }
                    if (code is 16 or 4121 or 4122) { await RefreshAccessTokenAsync(ct).ConfigureAwait(false); continue; }
                }
                throw BuildApiException(j);
            }
            if (j.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String)
            {
                string errName = errProp.GetString() ?? "";
                string desc = j.TryGetProperty("error_description", out var d) && d.ValueKind == JsonValueKind.String
                    ? d.GetString() ?? ""
                    : "";
                if (PikPakApiException.IsAuthErrorCodeOrMessage(0, errName, desc))
                    throw BuildApiException(j);
            }
            return j;
        }
    }

    // ---------- 业务 ----------
    public async Task<Dictionary<string, string>> RestoreAsync(string shareId, string[] fileIds,
        string[] ancestorIds, string passCodeToken, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object>
        {
            ["share_id"] = shareId,
            ["pass_code_token"] = passCodeToken ?? "",
            ["file_ids"] = fileIds,
            ["params"] = new Dictionary<string, object> { ["trace_file_ids"] = string.Join(",", fileIds) },
        };
        if (ancestorIds.Length > 0) body["ancestor_ids"] = ancestorIds;

        var resp = await RequestAsync("POST", "/drive/v1/share/restore", null, body, ct).ConfigureAwait(false);
        JsonElement paramsEl;
        if (resp.TryGetProperty("restore_status", out var st) && st.GetString() == "RESTORE_COMPLETE")
        {
            if (!resp.TryGetProperty("params", out paramsEl)) return new Dictionary<string, string>();
            return ParseTrace(paramsEl);
        }
        if (!resp.TryGetProperty("restore_task_id", out var tid))
            throw new PikPakApiException(-1, "restore failed: " + resp.ToString());

        // 轮询任务
        for (int i = 0; i < 60; i++)
        {
            await Task.Delay(1000, ct).ConfigureAwait(false);
            var task = await RequestAsync("GET", $"/drive/v1/tasks/{tid.GetString()}", null, null, ct).ConfigureAwait(false);
            string phase = task.TryGetProperty("phase", out var ph) ? ph.GetString() ?? "" : "";
            if (phase == "PHASE_TYPE_ERROR") throw new PikPakApiException(-1, "restore task error");
            if (phase == "PHASE_TYPE_COMPLETE")
            {
                if (task.TryGetProperty("params", out var p)) return ParseTrace(p);
                return new Dictionary<string, string>();
            }
        }
        throw new PikPakApiException(-1, "restore timeout");
    }

    private static Dictionary<string, string> ParseTrace(JsonElement paramsEl)
    {
        var result = new Dictionary<string, string>();
        if (!paramsEl.TryGetProperty("trace_file_ids", out var tf)) return result;
        if (tf.ValueKind == JsonValueKind.String)
        {
            var inner = JsonDocument.Parse(tf.GetString()!).RootElement;
            if (inner.ValueKind == JsonValueKind.Object)
                foreach (var p in inner.EnumerateObject())
                    result[p.Name] = p.Value.GetString() ?? "";
        }
        else if (tf.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in tf.EnumerateObject())
                result[p.Name] = p.Value.GetString() ?? "";
        }
        return result;
    }

    public async Task<OwnFile> GetOwnFileAsync(string fileId, CancellationToken ct = default)
    {
        var q = new Dictionary<string, string>
        {
            ["_magic"] = "2021",
            ["usage"] = "FETCH",
            ["thumbnail_size"] = "SIZE_LARGE",
        };
        var j = await RequestAsync("GET", $"/drive/v1/files/{fileId}", q, null, ct).ConfigureAwait(false);
        return new OwnFile(
            j.TryGetProperty("id", out var id) ? id.GetString() ?? fileId : fileId,
            j.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
            j.TryGetProperty("size", out var s) ? ParseLong(s) : 0,
            j.TryGetProperty("web_content_link", out var w) ? w.GetString() : null);
    }

    private static long ParseLong(JsonElement e)
        => e.ValueKind == JsonValueKind.String ? long.TryParse(e.GetString(), out var v) ? v : 0 : e.GetInt64();

    public async Task DeleteFilesAsync(IEnumerable<string> ids, CancellationToken ct = default)
    {
        var list = ids.Where(x => !string.IsNullOrEmpty(x)).ToArray();
        if (list.Length == 0) return;
        var body = new Dictionary<string, object> { ["ids"] = list };
        await RequestAsync("POST", "/drive/v1/files:batchDelete", null, body, ct).ConfigureAwait(false);
    }

    /// <summary>列出账号云盘某目录（parentId 空=根）下的文件（分页拉全）。</summary>
    public async Task<List<(string Id, string Name, long Size, string Kind, string ParentId)>> ListDriveFilesAsync(
        string parentId = "", CancellationToken ct = default)
    {
        var result = new List<(string, string, long, string, string)>();
        string pageToken = "";
        for (int page = 0; page < 50; page++)
        {
            var q = new Dictionary<string, string>
            {
                ["parent_id"] = parentId,
                ["thumbnail_size"] = "SIZE_MEDIUM",
                ["limit"] = "100",
                ["with_audit"] = "true",
                ["page_token"] = pageToken,
                ["filters"] = "{\"trashed\":{\"eq\":false},\"phase\":{\"eq\":\"PHASE_TYPE_COMPLETE\"}}",
            };
            var j = await RequestAsync("GET", "/drive/v1/files", q, null, ct).ConfigureAwait(false);
            if (j.TryGetProperty("files", out var fs) && fs.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in fs.EnumerateArray())
                {
                    result.Add((
                        f.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                        f.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                        f.TryGetProperty("size", out var s) ? ParseLong(s) : 0,
                        f.TryGetProperty("kind", out var k) ? k.GetString() ?? "" : "",
                        f.TryGetProperty("parent_id", out var p) ? p.GetString() ?? "" : ""));
                }
            }
            pageToken = j.TryGetProperty("next_page_token", out var t) ? t.GetString() ?? "" : "";
            if (pageToken.Length == 0) break;
        }
        return result;
    }

    public async Task<(long Limit, long Usage)> GetQuotaAsync(CancellationToken ct = default)
    {
        var j = await GetJsonAsync("GET", "/drive/v1/about", ct).ConfigureAwait(false);
        if (!j.TryGetProperty("quota", out var q)) return (0, 0);
        return (q.TryGetProperty("limit", out var l) ? ParseLong(l) : 0,
                q.TryGetProperty("usage", out var u) ? ParseLong(u) : 0);
    }
}
