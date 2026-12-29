using Nwzl.Core.PikPak;

namespace Nwzl.Core.Tests;

public class PikPakClientTests
{
    private const string AuthTokenJson = """
        {"access_token":"AT1","refresh_token":"RT1","expires_in":7200,"sub":"uid1","token_type":"Bearer"}
        """;
    private const string CaptchaJson = """{"captcha_token":"CAP1"}""";

    private static PikPakClient Make(FakeHttpHandler handler, string refreshToken = "RT0")
        => new(new HttpClient(handler), new PikPakClientOptions
        {
            DeviceId = "dev1",
            RefreshToken = refreshToken,
            ClientId = "YUMx5nI8ZU8Ap8pm",
            ClientVersion = "2.0.0",
            PackageName = "mypikpak.com",
        });

    [Fact]
    public async Task Login_refreshes_token_and_stores_it()
    {
        var h = new FakeHttpHandler();
        h.Enqueue(200, AuthTokenJson);
        var c = Make(h);

        await c.EnsureLoginAsync();

        Assert.Equal("AT1", c.AccessToken);
        Assert.Equal("RT1", c.RefreshToken);
        Assert.Equal("uid1", c.UserId);
        Assert.Single(h.Requests);
        Assert.Contains("/v1/auth/token", h.Requests[0].Url);
        Assert.Contains("refresh_token", h.Requests[0].Body);
    }

    [Fact]
    public async Task Api_request_fetches_captcha_then_calls_api_with_bearer()
    {
        var h = new FakeHttpHandler();
        h.Enqueue(200, AuthTokenJson);                 // login
        h.Enqueue(200, CaptchaJson);                   // captcha/init
        h.Enqueue(200, """{"quota":{"limit":100,"usage":10}}"""); // about
        var c = Make(h);
        await c.EnsureLoginAsync();

        var about = await c.GetJsonAsync("GET", "/drive/v1/about");

        Assert.Equal(100, about.GetProperty("quota").GetProperty("limit").GetInt64());
        Assert.Equal(3, h.Requests.Count);
        Assert.Contains("/v1/shield/captcha/init", h.Requests[1].Url);
        Assert.Contains("/drive/v1/about", h.Requests[2].Url);
        Assert.Contains("Bearer AT1", h.Requests[2].Headers.GetValueOrDefault("Authorization", ""));
    }

    [Fact]
    public async Task Captcha_error_code_9_retries_with_new_captcha()
    {
        var h = new FakeHttpHandler();
        h.Enqueue(200, AuthTokenJson);
        h.Enqueue(200, CaptchaJson);
        h.Enqueue(200, """{"error_code":9,"error":"captcha invalid"}""");
        h.Enqueue(200, CaptchaJson);
        h.Enqueue(200, """{"ok":true}""");
        var c = Make(h);
        await c.EnsureLoginAsync();

        var r = await c.GetJsonAsync("GET", "/drive/v1/files/x");
        Assert.True(r.GetProperty("ok").GetBoolean());
        Assert.Equal(5, h.Requests.Count);
    }

    [Fact]
    public async Task Access_token_error_code_triggers_refresh_and_retry()
    {
        var h = new FakeHttpHandler();
        h.Enqueue(200, AuthTokenJson);
        h.Enqueue(200, CaptchaJson);
        h.Enqueue(200, """{"error_code":16,"error":"token expired"}""");
        h.Enqueue(200, AuthTokenJson.Replace("AT1", "AT2").Replace("RT1", "RT2"));
        h.Enqueue(200, CaptchaJson);
        h.Enqueue(200, """{"ok":true}""");
        var c = Make(h);
        await c.EnsureLoginAsync();

        var r = await c.GetJsonAsync("GET", "/drive/v1/files/x");
        Assert.True(r.GetProperty("ok").GetBoolean());
        Assert.Equal("AT2", c.AccessToken);
    }

    [Fact]
    public async Task Restore_returns_trace_file_ids()
    {
        var h = new FakeHttpHandler();
        h.Enqueue(200, AuthTokenJson);
        h.Enqueue(200, CaptchaJson);
        h.Enqueue(200, """{"restore_status":"RESTORE_COMPLETE","params":{"trace_file_ids":"{\"shareFile1\":\"own1\"}"}}""");
        var c = Make(h);
        await c.EnsureLoginAsync();

        var trace = await c.RestoreAsync("share1", new[] { "shareFile1" }, Array.Empty<string>(), "");

        Assert.Equal("own1", trace["shareFile1"]);
        Assert.Contains("/drive/v1/share/restore", h.Requests[2].Url);
    }

    [Fact]
    public async Task GetOwnFile_returns_web_content_link()
    {
        var h = new FakeHttpHandler();
        h.Enqueue(200, AuthTokenJson);
        h.Enqueue(200, CaptchaJson);
        h.Enqueue(200, """{"id":"own1","name":"a.mp4","size":"12345","web_content_link":"https://dl-a1.mypikpak.com/x"}""");
        var c = Make(h);
        await c.EnsureLoginAsync();

        var f = await c.GetOwnFileAsync("own1");
        Assert.Equal("https://dl-a1.mypikpak.com/x", f.WebContentLink);
        Assert.Equal(12345, f.Size);
        Assert.Contains("usage=FETCH", h.Requests[2].Url);
    }

    [Fact]
    public async Task Quota_exceeded_error_surfaces_typed_exception()
    {
        var h = new FakeHttpHandler();
        h.Enqueue(200, AuthTokenJson);
        h.Enqueue(200, CaptchaJson);
        h.Enqueue(200, """{"error_code":3,"error":"downstream traffic exceeded","error_description":"Today's downstream traffic 20.1 G has exceeded the limit 20 G"}""");
        var c = Make(h);
        await c.EnsureLoginAsync();

        var ex = await Assert.ThrowsAsync<PikPakQuotaExhaustedException>(() => c.GetJsonAsync("GET", "/drive/v1/files/x"));
        Assert.True(ex.IsQuotaExceeded);
    }

    [Fact]
    public async Task Delete_files_batch_posts_ids()
    {
        var h = new FakeHttpHandler();
        h.Enqueue(200, AuthTokenJson);
        h.Enqueue(200, CaptchaJson);
        h.Enqueue(200, """{"ok":true}""");
        var c = Make(h);
        await c.EnsureLoginAsync();

        await c.DeleteFilesAsync(new[] { "own1", "own2" });
        Assert.Contains("batchDelete", h.Requests[2].Url);
        Assert.Contains("own1", h.Requests[2].Body);
    }

    [Fact]
    public async Task Retry_after_http_exception_uses_fresh_request_message()
    {
        var h = new FakeHttpHandler();
        h.Enqueue(_ => throw new HttpRequestException("transient drop"));
        h.Enqueue(200, AuthTokenJson);
        h.Enqueue(_ => throw new HttpRequestException("captcha drop"));
        h.Enqueue(200, CaptchaJson);
        h.Enqueue(_ => throw new HttpRequestException("api drop"));
        h.Enqueue(200, """{"ok":true}""");
        var c = Make(h);

        await c.EnsureLoginAsync();
        var r = await c.GetJsonAsync("GET", "/drive/v1/about");

        Assert.True(r.GetProperty("ok").GetBoolean());
        Assert.Equal(6, h.RequestMessages.Count);
        Assert.NotSame(h.RequestMessages[0], h.RequestMessages[1]);
        Assert.NotSame(h.RequestMessages[2], h.RequestMessages[3]);
        Assert.NotSame(h.RequestMessages[4], h.RequestMessages[5]);
    }

    [Fact]
    public async Task Refresh_4126_preserves_error_code_and_throws_auth_expired()
    {
        var h = new FakeHttpHandler();
        h.Enqueue(400, """{"error_code":4126,"error":"invalid_grant","error_description":"invalid refresh token"}""");
        var c = Make(h);

        var ex = await Assert.ThrowsAsync<PikPakAuthExpiredException>(() => c.EnsureLoginAsync());

        Assert.Equal(4126, ex.ErrorCode);
        Assert.Equal("invalid_grant", ex.ErrorName);
        Assert.True(ex.IsAuthError);
    }

    [Fact]
    public async Task Api_4126_or_invalid_grant_throws_auth_expired_without_refresh_loop()
    {
        var h = new FakeHttpHandler();
        h.Enqueue(200, AuthTokenJson);
        h.Enqueue(200, CaptchaJson);
        h.Enqueue(401, """{"error_code":4126,"error":"invalid_grant","error_description":"invalid refresh token"}""");
        var c = Make(h);
        await c.EnsureLoginAsync();

        var ex = await Assert.ThrowsAsync<PikPakAuthExpiredException>(() => c.GetJsonAsync("GET", "/drive/v1/about"));

        Assert.Equal(4126, ex.ErrorCode);
        Assert.True(ex.IsAuthError);
        Assert.Equal(3, h.Requests.Count);
    }

    [Fact]
    public async Task Api_invalid_grant_without_error_code_is_auth_expired()
    {
        var h = new FakeHttpHandler();
        h.Enqueue(200, AuthTokenJson);
        h.Enqueue(200, CaptchaJson);
        h.Enqueue(401, """{"error":"invalid_grant","error_description":"invalid_refresh_token"}""");
        var c = Make(h);
        await c.EnsureLoginAsync();

        var ex = await Assert.ThrowsAsync<PikPakAuthExpiredException>(() => c.GetJsonAsync("GET", "/drive/v1/about"));

        Assert.True(ex.IsAuthError);
        Assert.Equal("invalid_grant", ex.ErrorName);
    }

    [Fact]
    public async Task File_not_found_error_5_throws_typed_exception()
    {
        var h = new FakeHttpHandler();
        h.Enqueue(200, AuthTokenJson);
        h.Enqueue(200, CaptchaJson);
        h.Enqueue(404, """{"error_code":5,"error":"file_not_found","error_description":"File not found"}""");
        var c = Make(h);
        await c.EnsureLoginAsync();

        var ex = await Assert.ThrowsAsync<PikPakFileNotFoundException>(() => c.GetOwnFileAsync("own-missing"));

        Assert.Equal(5, ex.ErrorCode);
        Assert.True(ex.IsFileNotFound);
    }
}
