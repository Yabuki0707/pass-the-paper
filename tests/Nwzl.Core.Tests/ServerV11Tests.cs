using System.Net;
using System.Text;
using System.Text.Json;
using Nwzl.Core.Config;
using Nwzl.Core.Server;

namespace Nwzl.Core.Tests;

public sealed class ServerV11Tests : IDisposable
{
    private readonly string _root;
    private readonly string _webRoot;
    private readonly string _dataDir;
    private readonly byte[] _videoBytes;

    public ServerV11Tests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nwzl-v11-" + Guid.NewGuid().ToString("N"));
        _webRoot = Path.Combine(_root, "web");
        _dataDir = Path.Combine(_root, "data");
        _videoBytes = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();

        Directory.CreateDirectory(Path.Combine(_webRoot, "assets", "css"));
        Directory.CreateDirectory(Path.Combine(_webRoot, "assets", "js"));
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(Path.Combine(_root, "LibraryA"));
        Directory.CreateDirectory(Path.Combine(_root, ".hidden"));

        File.WriteAllText(Path.Combine(_webRoot, "index.html"), "<!doctype html><html><title>拿我纸来</title></html>");
        File.WriteAllText(Path.Combine(_webRoot, "assets", "css", "tokens.css"), ":root { --ink-950: #030304; }");
        File.WriteAllText(Path.Combine(_webRoot, "assets", "css", "base.css"), "body { margin: 0; }");
        File.WriteAllText(Path.Combine(_webRoot, "assets", "js", "pin.js"), "/* pin */");
        File.WriteAllText(Path.Combine(_webRoot, "assets", "js", "main.js"), "/* app */");
        File.WriteAllText(Path.Combine(_dataDir, "manifest.json"), """{"libraryName":"拿我纸来","librarySubtitle":"NWZL","videos":[]}""");

        File.WriteAllBytes(Path.Combine(_root, "LibraryA", "ready.mp4"), _videoBytes);
        File.WriteAllText(
            Path.Combine(_root, "LibraryA", "en.vtt"),
            "WEBVTT\n\n00:00:01.000 --> 00:00:03.500\nHello, world!\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // UTF-8 BOM + CRLF + commas in dialogue text + single-digit hour.
        string srt = "1\r\n0:00:01,250 --> 00:00:04,750\r\n你好，世界, hello!\r\n\r\n2\r\n00:00:05,000 --> 00:00:06,100\r\n第二行\r\n";
        File.WriteAllText(
            Path.Combine(_root, "LibraryA", "zh.srt"),
            srt,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        File.WriteAllText(Path.Combine(_root, ".hidden", "secret.vtt"), "WEBVTT\n\n00:00:00.000 --> 00:00:01.000\nSecret\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort cleanup */ }
    }

    private MediaServer CreateServer(
        string? pin = null,
        string disguise = "none",
        string? pwaName = null,
        bool enableSubtitles = true)
    {
        return new MediaServer(new MediaServerOptions
        {
            LibraryRoot = _root,
            DataDir = _dataDir,
            WebRoot = _webRoot,
            Host = "127.0.0.1",
            Port = 0,
            AllowLan = false,
            Pin = pin,
            PwaDisguise = disguise,
            PwaName = pwaName,
            EnableSubtitles = enableSubtitles,
        });
    }

    private static HttpClient CreateNoRedirectClient(Uri baseUri, CookieContainer? cookies = null)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = cookies is not null,
            CookieContainer = cookies ?? new CookieContainer(),
        };
        return new HttpClient(handler) { BaseAddress = baseUri };
    }

    [Fact]
    public async Task Pin_disabled_by_default_allows_access_and_reports_v110()
    {
        await using var server = CreateServer(pin: null);
        await server.StartAsync();
        Assert.False(server.PinEnabled);

        using var client = CreateNoRedirectClient(new Uri(server.BoundUrls[0]));

        using var health = await client.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        using (var doc = JsonDocument.Parse(await health.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("nwzl", doc.RootElement.GetProperty("service").GetString());
            Assert.Equal("1.1.5", doc.RootElement.GetProperty("version").GetString());
        }

        using var root = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, root.StatusCode);

        using var manifest = await client.GetAsync("/data/manifest.json");
        Assert.Equal(HttpStatusCode.OK, manifest.StatusCode);
    }

    [Fact]
    public async Task Pin_enabled_blocks_unauthenticated_and_allows_pin_screen_and_health()
    {
        await using var server = CreateServer(pin: "2468", disguise: "calculator");
        await server.StartAsync();
        Assert.True(server.PinEnabled);

        using var client = CreateNoRedirectClient(new Uri(server.BoundUrls[0]));

        // Health stays open & reports 1.1.5.
        using var health = await client.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        using (var doc = JsonDocument.Parse(await health.Content.ReadAsStringAsync()))
        {
            Assert.Equal("1.1.5", doc.RootElement.GetProperty("version").GetString());
        }

        // Root HTML redirects 302 to /pin.
        using var root = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, root.StatusCode);
        Assert.Equal("/pin", root.Headers.Location?.OriginalString);

        // Query string PIN never unlocks access.
        using var rootQs = await client.GetAsync("/?pin=2468");
        Assert.Equal(HttpStatusCode.Redirect, rootQs.StatusCode);

        using var manifestQs = await client.GetAsync("/data/manifest.json?pin=2468");
        Assert.Equal(HttpStatusCode.Unauthorized, manifestQs.StatusCode);

        // Protected API, media, manifest, sw, icon return 401.
        foreach (string path in new[]
        {
            "/data/manifest.json",
            "/media/LibraryA/ready.mp4",
            "/manifest.webmanifest",
            "/sw.js",
            "/icon.svg",
            "/assets/js/main.js",
        })
        {
            using var resp = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // PIN page & minimal assets render without auth.
        using var pinPage = await client.GetAsync("/pin");
        Assert.Equal(HttpStatusCode.OK, pinPage.StatusCode);
        string pinHtml = await pinPage.Content.ReadAsStringAsync();
        Assert.Contains("计算器", pinHtml);
        Assert.Contains("/assets/js/pin.js", pinHtml);

        foreach (string pub in new[] { "/assets/css/tokens.css", "/assets/css/base.css", "/assets/js/pin.js" })
        {
            using var resp = await client.GetAsync(pub);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
    }

    [Fact]
    public async Task Wrong_pin_fails_and_rate_limits_after_8_attempts()
    {
        await using var server = CreateServer(pin: "1357");
        await server.StartAsync();

        using var client = CreateNoRedirectClient(new Uri(server.BoundUrls[0]));

        for (int i = 0; i < 8; i++)
        {
            using var bad = await client.PostAsync(
                "/api/auth/pin",
                new StringContent("""{"pin":"0000"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        }

        // 9th attempt is rate-limited even with the correct PIN.
        using var locked = await client.PostAsync(
            "/api/auth/pin",
            new StringContent("""{"pin":"1357"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.True(locked.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task Correct_pin_sets_httponly_cookie_unlocks_routes_and_logout_clears_access()
    {
        await using var server = CreateServer(pin: "9527");
        await server.StartAsync();

        var cookies = new CookieContainer();
        var baseUri = new Uri(server.BoundUrls[0]);
        using var client = CreateNoRedirectClient(baseUri, cookies);

        // Tampered cookie is rejected.
        using (var rawClient = CreateNoRedirectClient(baseUri))
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/data/manifest.json");
            req.Headers.Add("Cookie", "nwzl_session=v1.9999999999.deadbeef.AAAA");
            using var forged = await rawClient.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, forged.StatusCode);
        }

        // JSON login succeeds and sets HttpOnly; SameSite=Lax cookie.
        using var login = await client.PostAsync(
            "/api/auth/pin",
            new StringContent("""{"pin":"9527"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        string setCookie = string.Join(";", login.Headers.GetValues("Set-Cookie"));
        Assert.Contains("nwzl_session=", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);

        // Protected routes are now accessible.
        using var root = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, root.StatusCode);

        using var manifest = await client.GetAsync("/data/manifest.json");
        Assert.Equal(HttpStatusCode.OK, manifest.StatusCode);

        using var media = await client.GetAsync("/media/LibraryA/ready.mp4");
        Assert.Equal(HttpStatusCode.OK, media.StatusCode);

        // Visiting /pin while authenticated redirects to /.
        using var pinRedir = await client.GetAsync("/pin");
        Assert.Equal(HttpStatusCode.Redirect, pinRedir.StatusCode);
        Assert.Equal("/", pinRedir.Headers.Location?.OriginalString);

        // Logout clears cookie and locks access again.
        using var logout = await client.PostAsync("/api/auth/logout", new StringContent("", Encoding.UTF8));
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);

        using var afterRoot = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, afterRoot.StatusCode);
        Assert.Equal("/pin", afterRoot.Headers.Location?.OriginalString);

        using var afterManifest = await client.GetAsync("/data/manifest.json");
        Assert.Equal(HttpStatusCode.Unauthorized, afterManifest.StatusCode);

        // Form-encoded login also works.
        using var formLogin = await client.PostAsync(
            "/api/auth/pin",
            new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("pin", "9527") }));
        Assert.Equal(HttpStatusCode.OK, formLogin.StatusCode);

        using var unlockedAgain = await client.GetAsync("/data/manifest.json");
        Assert.Equal(HttpStatusCode.OK, unlockedAgain.StatusCode);
    }

    [Fact]
    public async Task Pwa_manifest_icon_and_sw_respect_disguise_presets_and_custom_name()
    {
        await using var server = CreateServer(disguise: "notes", pwaName: "工作笔记");
        await server.StartAsync();

        using var client = CreateNoRedirectClient(new Uri(server.BoundUrls[0]));

        using var manifestResp = await client.GetAsync("/manifest.webmanifest");
        Assert.Equal(HttpStatusCode.OK, manifestResp.StatusCode);
        Assert.Equal("application/manifest+json", manifestResp.Content.Headers.ContentType?.MediaType);
        using (var doc = JsonDocument.Parse(await manifestResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("工作笔记", doc.RootElement.GetProperty("name").GetString());
            Assert.Equal("工作笔记", doc.RootElement.GetProperty("short_name").GetString());
        }

        // Valid preset override switches label and icon cleanly.
        using var calcManifest = await client.GetAsync("/manifest.webmanifest?preset=calculator");
        Assert.Equal(HttpStatusCode.OK, calcManifest.StatusCode);
        using (var doc = JsonDocument.Parse(await calcManifest.Content.ReadAsStringAsync()))
        {
            Assert.Equal("计算器", doc.RootElement.GetProperty("name").GetString());
            Assert.Equal("#111318", doc.RootElement.GetProperty("theme_color").GetString());
        }

        // Invalid preset falls back safely and never reflects raw query input.
        string badPreset = "<script>alert(1)</script>";
        using var badManifest = await client.GetAsync("/manifest.webmanifest?preset=" + Uri.EscapeDataString(badPreset));
        string badText = await badManifest.Content.ReadAsStringAsync();
        Assert.DoesNotContain("<script>", badText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alert(1)", badText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("工作笔记", badText);

        using var notesIcon = await client.GetAsync("/icon.svg");
        Assert.Equal(HttpStatusCode.OK, notesIcon.StatusCode);
        Assert.Equal("image/svg+xml", notesIcon.Content.Headers.ContentType?.MediaType);
        string notesSvg = await notesIcon.Content.ReadAsStringAsync();

        using var readerIcon = await client.GetAsync("/icon.svg?preset=reader");
        string readerSvg = await readerIcon.Content.ReadAsStringAsync();
        Assert.NotEqual(notesSvg, readerSvg);
        Assert.Contains("#60a5fa", readerSvg);

        using var swResp = await client.GetAsync("/sw.js");
        Assert.Equal(HttpStatusCode.OK, swResp.StatusCode);
        Assert.Equal("application/javascript", swResp.Content.Headers.ContentType?.MediaType);
        string swText = await swResp.Content.ReadAsStringAsync();
        Assert.Contains("NWZL_CLEAR_CACHE", swText);
        Assert.DoesNotContain("/media/", swText);
    }

    [Fact]
    public async Task Subtitles_serve_vtt_convert_srt_and_block_traversal()
    {
        await using var server = CreateServer(enableSubtitles: true);
        await server.StartAsync();

        using var client = CreateNoRedirectClient(new Uri(server.BoundUrls[0]));

        using var vttResp = await client.GetAsync("/media/LibraryA/en.vtt");
        Assert.Equal(HttpStatusCode.OK, vttResp.StatusCode);
        Assert.Equal("text/vtt", vttResp.Content.Headers.ContentType?.MediaType);
        Assert.Contains("00:00:01.000 --> 00:00:03.500", await vttResp.Content.ReadAsStringAsync());

        using var srtResp = await client.GetAsync("/media/LibraryA/zh.srt");
        Assert.Equal(HttpStatusCode.OK, srtResp.StatusCode);
        Assert.Equal("text/vtt", srtResp.Content.Headers.ContentType?.MediaType);
        byte[] rawBytes = await srtResp.Content.ReadAsByteArrayAsync();
        // Output must not start with UTF-8 BOM.
        Assert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF);
        string vtt = Encoding.UTF8.GetString(rawBytes);
        Assert.StartsWith("WEBVTT\n\n", vtt);
        Assert.Contains("00:00:01.250 --> 00:00:04.750", vtt);
        Assert.Contains("你好，世界, hello!", vtt);
        Assert.Contains("00:00:05.000 --> 00:00:06.100", vtt);

        // Compatibility route works too.
        using var compatSrt = await client.GetAsync("/LibraryA/zh.srt");
        Assert.Equal(HttpStatusCode.OK, compatSrt.StatusCode);
        Assert.Equal("text/vtt", compatSrt.Content.Headers.ContentType?.MediaType);

        // Path traversal, hidden dotfiles, and Windows ADS streams remain blocked.
        foreach (string badPath in new[]
        {
            "/media/..%2FLibraryA%2Fen.vtt",
            "/media/.hidden/secret.vtt",
            "/.hidden/secret.vtt",
            "/media/LibraryA/zh.srt:stream",
        })
        {
            using var resp = await client.GetAsync(badPath);
            Assert.True(
                resp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.NotFound,
                $"Expected blocked status for {badPath}, got {(int)resp.StatusCode}");
        }
    }

    [Fact]
    public async Task Subtitles_disabled_returns_403()
    {
        await using var server = CreateServer(enableSubtitles: false);
        await server.StartAsync();

        using var client = CreateNoRedirectClient(new Uri(server.BoundUrls[0]));

        using var vttResp = await client.GetAsync("/media/LibraryA/en.vtt");
        Assert.Equal(HttpStatusCode.Forbidden, vttResp.StatusCode);

        using var srtResp = await client.GetAsync("/media/LibraryA/zh.srt");
        Assert.Equal(HttpStatusCode.Forbidden, srtResp.StatusCode);
    }

    [Fact]
    public void FromConfig_maps_v110_server_options()
    {
        var cfg = new NwzlConfig
        {
            LibraryRoot = _root,
            Server = new ServerConfig
            {
                Pin = "  4321 ",
                PwaDisguise = "reader",
                PwaName = "  电子书 ",
                EnableSubtitles = false,
            },
        };

        var opts = MediaServerOptions.FromConfig(cfg);
        Assert.Equal("4321", opts.Pin);
        Assert.Equal("reader", opts.PwaDisguise);
        Assert.Equal("电子书", opts.PwaName);
        Assert.False(opts.EnableSubtitles);
    }

    [Fact]
    public async Task Logout_revokes_session_cookie_server_side()
    {
        await using var server = CreateServer(pin: "5678");
        await server.StartAsync();

        var baseUri = new Uri(server.BoundUrls[0]);
        using var client = CreateNoRedirectClient(baseUri);

        using var authResp = await client.PostAsync(
            "/api/auth/pin",
            new StringContent("""{"pin":"5678"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, authResp.StatusCode);
        string rawCookie = authResp.Headers.GetValues("Set-Cookie").First().Split(';', 2)[0];

        using (var okReq = new HttpRequestMessage(HttpMethod.Get, "/data/manifest.json"))
        {
            okReq.Headers.Add("Cookie", rawCookie);
            using var okResp = await client.SendAsync(okReq);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        }

        using (var logoutReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout"))
        {
            logoutReq.Headers.Add("Cookie", rawCookie);
            using var logoutResp = await client.SendAsync(logoutReq);
            Assert.Equal(HttpStatusCode.OK, logoutResp.StatusCode);
        }

        // Replaying the exact pre-logout cookie must now be rejected.
        using (var replayReq = new HttpRequestMessage(HttpMethod.Get, "/data/manifest.json"))
        {
            replayReq.Headers.Add("Cookie", rawCookie);
            using var replayResp = await client.SendAsync(replayReq);
            Assert.Equal(HttpStatusCode.Unauthorized, replayResp.StatusCode);
        }

        using (var replayRoot = new HttpRequestMessage(HttpMethod.Get, "/"))
        {
            replayRoot.Headers.Add("Cookie", rawCookie);
            using var replayRootResp = await client.SendAsync(replayRoot);
            Assert.Equal(HttpStatusCode.Found, replayRootResp.StatusCode);
            Assert.Equal("/pin", replayRootResp.Headers.Location?.ToString());
        }
    }

    [Fact]
    public async Task Media_route_serves_folder_literally_named_media()
    {
        string mediaFolder = Path.Combine(_root, "media");
        Directory.CreateDirectory(mediaFolder);
        await File.WriteAllTextAsync(
            Path.Combine(mediaFolder, "clip.srt"),
            "1\n00:00:01,000 --> 00:00:02,000\nMedia folder ok\n");

        await using var server = CreateServer(enableSubtitles: true);
        await server.StartAsync();

        using var client = CreateNoRedirectClient(new Uri(server.BoundUrls[0]));
        using var resp = await client.GetAsync("/media/media/clip.srt");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        string body = await resp.Content.ReadAsStringAsync();
        Assert.StartsWith("WEBVTT", body);
        Assert.Contains("Media folder ok", body);
    }

    [Fact]
    public void CliArgs_parses_all_v110_space_separated_value_flags()
    {
        var cli = Nwzl.Cli.CliArgs.Parse(new[]
        {
            "serve",
            "--pwa-disguise", "notes",
            "--pwa-name", "Demo Notes",
            "--url", "http://127.0.0.1:9/a.mp4",
            "--file", "urls.txt",
            "--source", "direct",
            "--from-file", "list.txt",
            "--out", "out_dir",
            "--crf", "28",
            "--max-height", "720",
            "--audio-bitrate", "96k",
            "--concurrency", "2",
            "--report", "r.jsonl",
            "--trash-dir", "trash",
            "--log", "dedupe.json",
        });

        Assert.Equal("notes", cli.GetString("pwa-disguise"));
        Assert.Equal("Demo Notes", cli.GetString("pwa-name"));
        Assert.Equal("http://127.0.0.1:9/a.mp4", cli.GetString("url"));
        Assert.Equal("urls.txt", cli.GetString("file"));
        Assert.Equal("direct", cli.GetString("source"));
        Assert.Equal("list.txt", cli.GetString("from-file"));
        Assert.Equal("out_dir", cli.GetString("out"));
        Assert.Equal(28, cli.GetInt("crf"));
        Assert.Equal(720, cli.GetInt("max-height"));
        Assert.Equal("96k", cli.GetString("audio-bitrate"));
        Assert.Equal(2, cli.GetInt("concurrency"));
        Assert.Equal("r.jsonl", cli.GetString("report"));
        Assert.Equal("trash", cli.GetString("trash-dir"));
        Assert.Equal("dedupe.json", cli.GetString("log"));
    }

    [Fact]
    public async Task Nested_data_dir_serves_thumbs_and_sprites_and_cjk_video_range_206()
    {
        using var dir = new TempDir();
        string nestedData = Path.Combine(dir.Path, "nwzl", "data");
        Directory.CreateDirectory(Path.Combine(nestedData, "thumbs"));
        Directory.CreateDirectory(Path.Combine(nestedData, "sprites"));
        File.WriteAllBytes(Path.Combine(nestedData, "thumbs", "v1.jpg"), new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 });
        File.WriteAllBytes(Path.Combine(nestedData, "sprites", "v1.jpg"), new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 });
        File.WriteAllText(Path.Combine(nestedData, "secret.json"), "{}");
        string folder = Path.Combine(dir.Path, "示例目录");
        Directory.CreateDirectory(folder);
        string videoName = "示例 视频（番外）测试！.mp4";
        byte[] payload = Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray();
        File.WriteAllBytes(Path.Combine(folder, videoName), payload);

        await using var server = new MediaServer(new MediaServerOptions
        {
            LibraryRoot = dir.Path,
            DataDir = nestedData,
            WebRoot = dir.Path,
            Host = "127.0.0.1",
            Port = 0,
            Pin = "2468",
        });
        await server.StartAsync();

        var handler = new HttpClientHandler { UseCookies = true, CookieContainer = new System.Net.CookieContainer(), AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { BaseAddress = new Uri(server.BoundUrls[0]) };

        using var login = await client.PostAsync("/api/auth/pin",
            new StringContent("""{"pin":"2468"}""", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        using var thumb = await client.GetAsync("/nwzl/data/thumbs/v1.jpg");
        Assert.Equal(HttpStatusCode.OK, thumb.StatusCode);
        Assert.Equal("image/jpeg", thumb.Content.Headers.ContentType?.MediaType);

        using var sprite = await client.GetAsync("/nwzl/data/sprites/v1.jpg");
        Assert.Equal(HttpStatusCode.OK, sprite.StatusCode);

        using var secret = await client.GetAsync("/nwzl/data/secret.json");
        Assert.Equal(HttpStatusCode.NotFound, secret.StatusCode);

        string encUrl = "/" + Uri.EscapeDataString("示例目录") + "/" + Uri.EscapeDataString(videoName);
        using var req = new HttpRequestMessage(HttpMethod.Get, encUrl);
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1023);
        using var vid = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.PartialContent, vid.StatusCode);
        Assert.Equal("video/mp4", vid.Content.Headers.ContentType?.MediaType);
        Assert.Equal(1024, (await vid.Content.ReadAsByteArrayAsync()).Length);
        Assert.Equal(0, vid.Content.Headers.ContentRange?.From);
        Assert.Equal(1023, vid.Content.Headers.ContentRange?.To);
    }
}
