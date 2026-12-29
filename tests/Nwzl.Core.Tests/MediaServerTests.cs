using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Nwzl.Core.Server;

namespace Nwzl.Core.Tests;

public class MediaServerTests : IAsyncLifetime
{
    private readonly string _root;
    private readonly string _webRoot;
    private readonly string _dataDir;
    private readonly byte[] _videoBytes;
    private MediaServer _server = null!;
    private HttpClient _client = null!;
    private Uri _baseUri = null!;

    public MediaServerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nwzl-srv-" + Guid.NewGuid().ToString("N"));
        _webRoot = Path.Combine(_root, "web");
        _dataDir = Path.Combine(_root, "data");
        _videoBytes = Enumerable.Range(0, 128).Select(i => (byte)i).ToArray();
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_webRoot, "assets", "js"));
        Directory.CreateDirectory(Path.Combine(_webRoot, "assets", "css"));
        Directory.CreateDirectory(Path.Combine(_dataDir, "thumbs"));
        Directory.CreateDirectory(Path.Combine(_dataDir, "sprites"));
        Directory.CreateDirectory(Path.Combine(_root, "LibraryA"));
        Directory.CreateDirectory(Path.Combine(_root, ".hidden"));

        File.WriteAllText(Path.Combine(_webRoot, "index.html"), "<!doctype html><html><title>拿我纸来</title></html>");
        File.WriteAllText(Path.Combine(_webRoot, "assets", "js", "main.js"), "console.log('nwzl');");
        File.WriteAllText(Path.Combine(_webRoot, "assets", "secret.env"), "SECRET=1");
        File.WriteAllText(Path.Combine(_dataDir, "manifest.json"), """{"libraryName":"拿我纸来","librarySubtitle":"NWZL","videos":[]}""");
        File.WriteAllText(Path.Combine(_dataDir, "other.json"), """{"private":true}""");
        File.WriteAllBytes(Path.Combine(_dataDir, "thumbs", "a.jpg"), new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });

        File.WriteAllBytes(Path.Combine(_root, "LibraryA", "ready.mp4"), _videoBytes);
        File.WriteAllBytes(Path.Combine(_root, "LibraryA", "sample.mp4"), _videoBytes);
        File.WriteAllText(Path.Combine(_root, "LibraryA", "sample.mp4.dlstate.json"), """{"blocks":[]}""");
        File.WriteAllText(Path.Combine(_root, "LibraryA", "secret.env"), "API_KEY=secret");
        File.WriteAllText(Path.Combine(_root, "LibraryA", "config.json"), """{"key":"secret"}""");
        File.WriteAllBytes(Path.Combine(_root, "LibraryA", "cert.pfx"), new byte[] { 1, 2, 3, 4 });
        File.WriteAllText(Path.Combine(_root, "LibraryA", "debug.log"), "sensitive log");
        File.WriteAllBytes(Path.Combine(_root, ".hidden", "x.mp4"), _videoBytes);

        _server = new MediaServer(new MediaServerOptions
        {
            LibraryRoot = _root,
            DataDir = _dataDir,
            WebRoot = _webRoot,
            Host = "127.0.0.1",
            Port = 0,
            AllowLan = false,
            MaxConcurrentRequests = 16,
        });

        await _server.StartAsync();
        Assert.NotEmpty(_server.BoundUrls);
        _baseUri = new Uri(_server.BoundUrls[0]);
        _client = new HttpClient { BaseAddress = _baseUri };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _server.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort cleanup */ }
    }

    [Fact]
    public async Task Health_endpoint_returns_200_json_and_security_headers()
    {
        using var resp = await _client.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        Assert.Equal("nosniff", resp.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", resp.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("no-referrer", resp.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("same-origin", resp.Headers.GetValues("Cross-Origin-Resource-Policy").Single());
        Assert.True(resp.Headers.Contains("Content-Security-Policy"));

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("nwzl", doc.RootElement.GetProperty("service").GetString());
        Assert.Equal("1.1.2", doc.RootElement.GetProperty("version").GetString());
    }

    [Fact]
    public async Task Static_web_and_manifest_allowlist_routes_work()
    {
        using var root = await _client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, root.StatusCode);
        Assert.Contains("拿我纸来", await root.Content.ReadAsStringAsync());

        using var js = await _client.GetAsync("/assets/js/main.js");
        Assert.Equal(HttpStatusCode.OK, js.StatusCode);

        using var assetSecret = await _client.GetAsync("/assets/secret.env");
        AssertBlocked(assetSecret.StatusCode);

        using var manifest = await _client.GetAsync("/data/manifest.json");
        Assert.Equal(HttpStatusCode.OK, manifest.StatusCode);

        using var thumb = await _client.GetAsync("/data/thumbs/a.jpg");
        Assert.Equal(HttpStatusCode.OK, thumb.StatusCode);

        using var other = await _client.GetAsync("/data/other.json");
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }

    [Theory]
    [InlineData("/media/LibraryA/ready.mp4")]
    [InlineData("/LibraryA/ready.mp4")]
    public async Task Valid_mp4_supports_range_partial_content(string path)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Range = new RangeHeaderValue(0, 15);

        using var resp = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
        Assert.Equal("video/mp4", resp.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new ContentRangeHeaderValue(0, 15, _videoBytes.Length), resp.Content.Headers.ContentRange);

        byte[] body = await resp.Content.ReadAsByteArrayAsync();
        Assert.Equal(16, body.Length);
        Assert.Equal(_videoBytes[..16], body);
    }

    [Theory]
    [InlineData("/media/..%2Fsecret.env")]
    [InlineData("/media/LibraryA/..%2F..%2Fdata%2Fmanifest.json")]
    [InlineData("/media/.hidden/x.mp4")]
    [InlineData("/.hidden/x.mp4")]
    [InlineData("/media/LibraryA/secret.env")]
    [InlineData("/LibraryA/secret.env")]
    [InlineData("/media/LibraryA/config.json")]
    [InlineData("/LibraryA/config.json")]
    [InlineData("/media/LibraryA/cert.pfx")]
    [InlineData("/LibraryA/cert.pfx")]
    [InlineData("/media/LibraryA/debug.log")]
    [InlineData("/LibraryA/debug.log")]
    [InlineData("/media/LibraryA/sample.mp4.dlstate.json")]
    [InlineData("/LibraryA/sample.mp4.dlstate.json")]
    [InlineData("/media/LibraryA/sample.mp4")]
    [InlineData("/LibraryA/sample.mp4")]
    [InlineData("/media/LibraryA/ready.mp4:stream")]
    public async Task Blocks_traversal_dotfiles_sensitive_extensions_and_incomplete_downloads(string path)
    {
        using var resp = await _client.GetAsync(path);
        AssertBlocked(resp.StatusCode);
    }

    [Fact]
    public async Task Blocks_literal_dotdot_traversal_on_wire()
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(_baseUri.Host, _baseUri.Port);
        await using var stream = tcp.GetStream();

        string rawReq = $"GET /media/../LibraryA/ready.mp4 HTTP/1.1\r\nHost: {_baseUri.Authority}\r\nConnection: close\r\n\r\n";
        byte[] reqBytes = Encoding.ASCII.GetBytes(rawReq);
        await stream.WriteAsync(reqBytes);

        using var reader = new StreamReader(stream, Encoding.ASCII);
        string? statusLine = await reader.ReadLineAsync();
        Assert.NotNull(statusLine);
        Assert.True(
            statusLine!.Contains(" 400 ") || statusLine.Contains(" 403 ") || statusLine.Contains(" 404 "),
            $"Expected 400/403/404 for literal traversal, got: {statusLine}");
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("*")]
    [InlineData("192.168.1.10")]
    public void AllowLan_false_rejects_non_loopback_hosts(string host)
    {
        Assert.Throws<InvalidOperationException>(() => new MediaServer(new MediaServerOptions
        {
            LibraryRoot = _root,
            DataDir = _dataDir,
            WebRoot = _webRoot,
            Host = host,
            Port = 0,
            AllowLan = false,
        }));
    }

    [Fact]
    public void Web_assets_contain_no_legacy_brand_strings()
    {
        string repoWeb = FindRepoWebDir();
        string[] forbidden = { "暗房", "DARKROOM", "build-manifest.ps1", "启动.bat", "更新清单.bat" };

        foreach (string file in Directory.EnumerateFiles(repoWeb, "*", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(file);
            foreach (string token in forbidden)
            {
                Assert.DoesNotContain(token, text, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private static void AssertBlocked(HttpStatusCode status)
    {
        Assert.True(
            status is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.NotFound,
            $"Expected 400/403/404, got {(int)status} {status}");
    }

    private static string FindRepoWebDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "web", "index.html");
            if (File.Exists(candidate))
                return Path.Combine(dir.FullName, "web");
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository web/ directory.");
    }
}
