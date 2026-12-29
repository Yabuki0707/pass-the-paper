using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Nwzl.Core.Accounts;
using Nwzl.Core.Common;
using Nwzl.Core.Config;
using Nwzl.Core.Download;
using Nwzl.Core.Lanes;
using Nwzl.Core.Monitor;
using Nwzl.Core.PikPak;
using Nwzl.Core.Pipeline;
using Nwzl.Core.Sources;

namespace Nwzl.Core.Tests;

public sealed class DirectHttpDownloadSourceTests
{
    [Theory]
    [InlineData("http://example.com/a.mp4", true)]
    [InlineData("https://cdn.example.com/path/file.mkv?token=abc", true)]
    [InlineData("ftp://example.com/a.mp4", false)]
    [InlineData("pikpak://share/file", false)]
    [InlineData("not-a-url", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void CanHandle_validates_http_and_https_urls(string input, bool expected)
    {
        using var src = new DirectHttpDownloadSource(new HttpClient(new FakeHttpHandler()));
        Assert.Equal(expected, src.CanHandle(input));
    }

    [Fact]
    public async Task Resolve_uses_head_for_size_accept_ranges_and_content_disposition()
    {
        var handler = new FakeHttpHandler();
        handler.Enqueue(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Array.Empty<byte>()),
            };
            resp.Content.Headers.ContentLength = 1048576;
            resp.Headers.AcceptRanges.Add("bytes");
            resp.Content.Headers.TryAddWithoutValidation(
                "Content-Disposition",
                "attachment; filename=\"fallback.mp4\"; filename*=UTF-8''%E6%B5%8B%E8%AF%95%E8%A7%86%E9%A2%91.mp4");
            return resp;
        });

        using var src = new DirectHttpDownloadSource(new HttpClient(handler));
        var item = SourceItem.FromUrl("https://cdn.example.com/dl?id=1");
        var resolved = await src.ResolveAsync(item);

        Assert.Single(handler.Requests);
        Assert.Equal("HEAD", handler.Requests[0].Method);
        Assert.Equal("https://cdn.example.com/dl?id=1", resolved.Url);
        Assert.Equal("测试视频.mp4", resolved.FileName);
        Assert.Equal(1048576, resolved.Size);
        Assert.True(resolved.SupportsRange);
    }

    [Fact]
    public async Task Resolve_reports_no_range_support_when_accept_ranges_is_none_or_absent()
    {
        var handler = new FakeHttpHandler();
        handler.Enqueue(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Array.Empty<byte>()),
            };
            resp.Content.Headers.ContentLength = 4096;
            resp.Headers.AcceptRanges.Add("none");
            return resp;
        });
        handler.Enqueue(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Array.Empty<byte>()),
            };
            resp.Content.Headers.ContentLength = 8192;
            return resp;
        });

        using var src = new DirectHttpDownloadSource(new HttpClient(handler));
        var r1 = await src.ResolveAsync(SourceItem.FromUrl("https://cdn.example.com/no-range.bin"));
        var r2 = await src.ResolveAsync(SourceItem.FromUrl("https://cdn.example.com/absent.bin"));

        Assert.False(r1.SupportsRange);
        Assert.Equal("no-range.bin", r1.FileName);
        Assert.Equal(4096, r1.Size);

        Assert.False(r2.SupportsRange);
        Assert.Equal("absent.bin", r2.FileName);
        Assert.Equal(8192, r2.Size);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Resolve_falls_back_to_range_get_when_head_rejected()
    {
        var handler = new FakeHttpHandler();
        handler.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.MethodNotAllowed));
        handler.Enqueue(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("bytes=0-0", req.Headers.Range?.ToString());
            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(new byte[] { 0x42 }),
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://edge.example.com/final/movie.mkv"),
            };
            resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 0, 2048);
            return resp;
        });

        using var src = new DirectHttpDownloadSource(new HttpClient(handler));
        var resolved = await src.ResolveAsync(SourceItem.FromUrl("https://cdn.example.com/redirect?id=99"));

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("https://cdn.example.com/redirect?id=99", resolved.Url);
        Assert.Equal("movie.mkv", resolved.FileName);
        Assert.Equal(2048, resolved.Size);
        Assert.True(resolved.SupportsRange);
    }

    [Fact]
    public async Task Resolve_sanitizes_traversal_filename_and_masks_query_secrets_on_error()
    {
        var handler = new FakeHttpHandler();
        handler.Enqueue(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Array.Empty<byte>()),
            };
            resp.Content.Headers.ContentLength = 100;
            resp.Headers.AcceptRanges.Add("bytes");
            resp.Content.Headers.TryAddWithoutValidation(
                "Content-Disposition",
                "attachment; filename=\"../../secret/clip.mp4\"");
            return resp;
        });
        handler.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        using var src = new DirectHttpDownloadSource(new HttpClient(handler));
        var ok = await src.ResolveAsync(SourceItem.FromUrl("https://cdn.example.com/a"));
        Assert.Equal("clip.mp4", ok.FileName);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            src.ResolveAsync(SourceItem.FromUrl("https://cdn.example.com/f.mp4?token=TOP_SECRET_TOK&sig=SIG_999")));
        Assert.DoesNotContain("TOP_SECRET_TOK", ex.Message);
        Assert.DoesNotContain("SIG_999", ex.Message);
        Assert.Contains("token=***", ex.Message);
        Assert.Contains("sig=***", ex.Message);
    }
}

public sealed class PikPakDownloadSourceTests
{
    [Theory]
    [InlineData("pikpak://VOabc/file1", true)]
    [InlineData("https://mypikpak.com/s/VOabc123", true)]
    [InlineData("https://www.mypikpak.com/s/VOabc123", true)]
    [InlineData("https://example.com/s/VOabc123", false)]
    [InlineData("ftp://mypikpak.com/file", false)]
    public void CanHandle_matches_pikpak_uris_only(string input, bool expected)
    {
        var src = new PikPakDownloadSource(new FakePikPakGateway());
        Assert.Equal(expected, src.CanHandle(input));
    }

    [Fact]
    public async Task Resolve_refresh_and_release_preserve_own_id_and_recover_from_error_5()
    {
        var gw = new FakePikPakGateway { NextOwnId = "own-new" };
        gw.UrlByFileId["own-new"] = "https://dl.example.com/new";
        gw.OnGetOwnFile = id => id == "own-stale"
            ? new PikPakFileNotFoundException(5, "error 5: file_not_found", "file_not_found")
            : null;

        var src = new PikPakDownloadSource(gw, defaultShareId: "SHARE1");
        var item = new SourceItem(
            Id: "f1",
            Name: "video.mp4",
            Size: 524288,
            Ancestors: new[] { "anc" },
            Metadata: new Dictionary<string, string> { ["ownId"] = "own-stale" });

        var resolved = await src.ResolveAsync(item);
        Assert.Equal("https://dl.example.com/new", resolved.Url);
        Assert.Equal("own-new", resolved.Handle);
        Assert.True(resolved.SupportsRange);
        Assert.Equal(new[] { "f1" }, gw.Restored);

        gw.UrlByFileId["own-new"] = "https://dl.example.com/refreshed";
        var refreshed = await src.RefreshAsync(item, resolved);
        Assert.NotNull(refreshed);
        Assert.Equal("https://dl.example.com/refreshed", refreshed!.Url);
        Assert.Equal("own-new", refreshed.Handle);

        await src.ReleaseAsync(item, refreshed);
        Assert.Equal(new[] { "own-new" }, gw.Deleted);
    }
}

public sealed class ExternalResolverSourceTests
{
    [Fact]
    public async Task Resolve_uses_argument_list_without_shell_interpolation_and_parses_json()
    {
        ProcessStartInfo? capturedPsi = null;
        TimeSpan capturedTimeout = TimeSpan.Zero;

        var cfg = new ExternalResolverConfig
        {
            Name = "custom-resolver",
            Executable = "my-resolver",
            Args = new() { "resolve", "--url", "{url}", "--format", "json" },
            UrlPrefixes = new() { "https://example.org/share/" },
            TimeoutSeconds = 15,
            Env = new() { ["API_TOKEN"] = "super_secret_env_token" },
            Enabled = true,
        };

        var src = new ExternalResolverSource(cfg, (psi, timeout, _) =>
        {
            capturedPsi = psi;
            capturedTimeout = timeout;
            const string json = """
            {
              "url": "https://cdn.example.org/video.mp4?ok=1",
              "fileName": "lesson 01.mp4",
              "size": "524288",
              "headers": {
                "Referer": "https://example.org/\r\nX-Injected: evil",
                "Authorization": "Bearer abc"
              },
              "supportsRange": true
            }
            """;
            return Task.FromResult(new ProcessResult(0, json, "", TimedOut: false));
        });

        const string trickyUrl = "https://example.org/share/id;whoami&$(echo pwn)|\"quoted\"";
        Assert.True(src.CanHandle(trickyUrl));
        Assert.False(src.CanHandle("https://other.org/file"));

        var resolved = await src.ResolveAsync(SourceItem.FromUrl(trickyUrl));

        Assert.NotNull(capturedPsi);
        Assert.False(capturedPsi!.UseShellExecute);
        Assert.Equal("my-resolver", capturedPsi.FileName);
        Assert.Equal(TimeSpan.FromSeconds(15), capturedTimeout);
        Assert.Equal(new[] { "resolve", "--url", trickyUrl, "--format", "json" }, capturedPsi.ArgumentList.ToArray());
        Assert.Equal("super_secret_env_token", capturedPsi.Environment["API_TOKEN"]);

        Assert.Equal("https://cdn.example.org/video.mp4?ok=1", resolved.Url);
        Assert.Equal("lesson 01.mp4", resolved.FileName);
        Assert.Equal(524288, resolved.Size);
        Assert.True(resolved.SupportsRange);
        Assert.NotNull(resolved.Headers);
        Assert.DoesNotContain("\r", resolved.Headers!["Referer"]);
        Assert.DoesNotContain("\n", resolved.Headers["Referer"]);
    }

    [Fact]
    public async Task Resolve_appends_url_when_placeholder_absent_and_masks_secrets_on_errors_and_timeouts()
    {
        var capturedArgs = new List<string>();
        var cfg = new ExternalResolverConfig
        {
            Name = "ext",
            Executable = "resolver-bin",
            Args = new() { "--json" },
            TimeoutSeconds = 5,
            Env = new() { ["RESOLVER_SECRET"] = "ENV_SECRET_XYZ123" },
        };

        var failingSrc = new ExternalResolverSource(cfg, (psi, _, _) =>
        {
            capturedArgs.AddRange(psi.ArgumentList);
            return Task.FromResult(new ProcessResult(
                2,
                "",
                "auth failed with ENV_SECRET_XYZ123 and Bearer jwt_abc_token_999 for https://x.test/a?token=QSECRET",
                TimedOut: false));
        });

        var err = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            failingSrc.ResolveAsync(SourceItem.FromUrl("https://x.test/a?token=QSECRET")));
        Assert.Equal(new[] { "--json", "https://x.test/a?token=QSECRET" }, capturedArgs);
        Assert.DoesNotContain("ENV_SECRET_XYZ123", err.Message);
        Assert.DoesNotContain("jwt_abc_token_999", err.Message);
        Assert.DoesNotContain("QSECRET", err.Message);

        var timeoutSrc = new ExternalResolverSource(cfg, (_, _, _) =>
            Task.FromResult(new ProcessResult(-1, "", "", TimedOut: true)));

        var tex = await Assert.ThrowsAsync<TimeoutException>(() =>
            timeoutSrc.ResolveAsync(SourceItem.FromUrl("https://x.test/b?sig=SIG_SECRET&key=ENV_SECRET_XYZ123")));
        Assert.DoesNotContain("SIG_SECRET", tex.Message);
        Assert.DoesNotContain("ENV_SECRET_XYZ123", tex.Message);
    }

    [Fact]
    public async Task Resolve_rejects_non_http_url_and_invalid_json()
    {
        var cfg = new ExternalResolverConfig { Name = "bad", Executable = "tool" };
        var nonHttp = new ExternalResolverSource(cfg, (_, _, _) =>
            Task.FromResult(new ProcessResult(0, """{"url":"file:///etc/passwd","size":10}""", "", false)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            nonHttp.ResolveAsync(SourceItem.FromUrl("https://example.com/a")));

        var badJson = new ExternalResolverSource(cfg, (_, _, _) =>
            Task.FromResult(new ProcessResult(0, "not-json-secret-value", "", false)));
        var jex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            badJson.ResolveAsync(SourceItem.FromUrl("https://example.com/a")));
        Assert.DoesNotContain("not-json-secret-value", jex.Message);
    }

    [Fact]
    public void CanHandle_is_false_when_prefixes_empty_or_disabled()
    {
        var emptyPrefix = new ExternalResolverSource(new ExternalResolverConfig
        {
            Name = "empty",
            Executable = "tool",
            UrlPrefixes = new(),
            Enabled = true,
        });
        Assert.False(emptyPrefix.CanHandle("https://example.com/a"));

        var disabled = new ExternalResolverSource(new ExternalResolverConfig
        {
            Name = "off",
            Executable = "tool",
            UrlPrefixes = new() { "https://example.com/" },
            Enabled = false,
        });
        Assert.False(disabled.CanHandle("https://example.com/a"));
    }
}

public sealed class SourceRegistryTests
{
    [Fact]
    public void Auto_routing_prefers_longest_external_prefix_then_pikpak_then_direct()
    {
        var reg = new SourceRegistry();
        reg.Register(new PikPakDownloadSource(new FakePikPakGateway()));
        reg.Register(new DirectHttpDownloadSource(new HttpClient(new FakeHttpHandler())));
        reg.Register(new ExternalResolverSource(new ExternalResolverConfig
        {
            Name = "short",
            Executable = "short-bin",
            UrlPrefixes = new() { "https://example.com/" },
        }));
        reg.Register(new ExternalResolverSource(new ExternalResolverConfig
        {
            Name = "long",
            Executable = "long-bin",
            UrlPrefixes = new() { "https://example.com/vip/" },
        }));
        reg.Register(new ExternalResolverSource(new ExternalResolverConfig
        {
            Name = "disabled",
            Executable = "off-bin",
            UrlPrefixes = new() { "https://example.com/vip/special/" },
            Enabled = false,
        }));

        Assert.Equal("long", reg.Resolve("https://example.com/vip/special/video")?.Name);
        Assert.Equal("short", reg.Resolve("https://example.com/normal/video")?.Name);
        Assert.Equal("pikpak", reg.Resolve("https://mypikpak.com/s/VOxyz")?.Name);
        Assert.Equal("direct", reg.Resolve("https://cdn.other.test/file.mp4")?.Name);

        // Explicit lookup does not fall back when missing.
        Assert.Equal("direct", reg.Resolve("https://mypikpak.com/s/VOxyz", "direct")?.Name);
        Assert.Null(reg.Resolve("https://cdn.other.test/file.mp4", "missing-source"));
    }

    [Fact]
    public void CreateDefault_rejects_reserved_external_resolver_names()
    {
        var cfg = new NwzlConfig
        {
            ExternalResolvers = new()
            {
                new ExternalResolverConfig { Name = "direct", Executable = "x" },
            },
        };
        Assert.Throws<InvalidDataException>(() => SourceRegistry.CreateDefault(cfg));
    }
}

public sealed class FilePipelineSourceAndSupervisorQuotaTests
{
    private sealed class FakeDownloadSource : IDownloadSource
    {
        public string Name => "fake";
        public string Kind => "external";
        public int ResolveCalls { get; private set; }
        public int RefreshCalls { get; private set; }
        public int ReleaseCalls { get; private set; }
        public Func<SourceItem, ResolvedDownload> OnResolve { get; set; } =
            item => new ResolvedDownload("https://dl.test/1", item.Name, item.Size, SupportsRange: true, Handle: "h1");
        public Func<SourceItem, ResolvedDownload, ResolvedDownload?> OnRefresh { get; set; } =
            (_, prev) => prev with { Url = "https://dl.test/refreshed" };

        public bool CanHandle(string input) => true;

        public Task<ResolvedDownload> ResolveAsync(SourceItem item, CancellationToken ct = default)
        {
            ResolveCalls++;
            return Task.FromResult(OnResolve(item));
        }

        public Task<ResolvedDownload?> RefreshAsync(SourceItem item, ResolvedDownload previous, CancellationToken ct = default)
        {
            RefreshCalls++;
            return Task.FromResult(OnRefresh(item, previous));
        }

        public Task ReleaseAsync(SourceItem item, ResolvedDownload resolved, CancellationToken ct = default)
        {
            ReleaseCalls++;
            return Task.CompletedTask;
        }
    }

    private static LaneRegistry OneLane()
    {
        var r = new LaneRegistry();
        r.Add(new LaneConfig("a", "direct", "", null, 2));
        return r;
    }

    [Fact]
    public async Task FilePipeline_runs_source_items_with_refresh_and_release()
    {
        using var dir = new TempDir();
        int fetches = 0;
        var fetcher = new FakeBlockFetcher
        {
            BeforeFetch = (_, _, _) =>
            {
                if (Interlocked.Increment(ref fetches) == 1)
                    throw new FetchException(FetchErrorKind.LinkExpired, "403 desc=11");
            },
        };
        var source = new FakeDownloadSource
        {
            OnResolve = _ => new ResolvedDownload("https://dl.test/old", "resolved.mp4", 262144 * 2, SupportsRange: true, Handle: "handle-1"),
        };
        var state = new PipelineState(dir.Path);
        var pipeline = new FilePipeline(fetcher, state, dir.Path, OneLane());

        var results = await pipeline.RunAsync(source, new[] { SourceItem.FromUrl("https://origin.test/v1") }, CancellationToken.None);

        Assert.Single(results);
        Assert.Equal(FileOutcome.Done, results[0].Outcome);
        Assert.Equal("resolved.mp4", results[0].File.Name);
        Assert.Equal(1, source.ResolveCalls);
        Assert.Equal(1, source.RefreshCalls);
        Assert.Equal(1, source.ReleaseCalls);
        Assert.True(File.Exists(Path.Combine(dir.Path, "resolved.mp4")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "resolved.mp4.dlstate.json")));
    }

    [Fact]
    public async Task FilePipeline_rejects_non_range_and_unknown_size_and_releases_handle()
    {
        using var dir = new TempDir();
        var nonRange = new FakeDownloadSource
        {
            OnResolve = _ => new ResolvedDownload("https://dl.test/a", "a.mp4", 262144, SupportsRange: false, Handle: "h-nr"),
        };
        var unknownSize = new FakeDownloadSource
        {
            OnResolve = _ => new ResolvedDownload("https://dl.test/b", "b.mp4", 0, SupportsRange: true, Handle: "h-sz"),
        };
        var pipeline = new FilePipeline(new FakeBlockFetcher(), new PipelineState(dir.Path), dir.Path, OneLane());

        var r1 = await pipeline.ProcessSourceItemAsync(nonRange, SourceItem.FromUrl("https://origin.test/a"), CancellationToken.None);
        var r2 = await pipeline.ProcessSourceItemAsync(unknownSize, SourceItem.FromUrl("https://origin.test/b"), CancellationToken.None);

        Assert.Equal(FileOutcome.Failed, r1.Outcome);
        Assert.Contains("range", r1.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, nonRange.ReleaseCalls);

        Assert.Equal(FileOutcome.Failed, r2.Outcome);
        Assert.Contains("size", r2.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, unknownSize.ReleaseCalls);
    }

    [Fact]
    public async Task FilePipeline_skips_completed_source_item_after_resolving_name_and_size()
    {
        using var dir = new TempDir();
        File.WriteAllBytes(Path.Combine(dir.Path, "already.mp4"), new byte[262144]);
        var source = new FakeDownloadSource
        {
            OnResolve = _ => new ResolvedDownload("https://dl.test/a", "already.mp4", 262144, SupportsRange: true, Handle: "h-skip"),
        };
        var fetcher = new FakeBlockFetcher();
        var pipeline = new FilePipeline(fetcher, new PipelineState(dir.Path), dir.Path, OneLane());

        var res = await pipeline.ProcessSourceItemAsync(source, SourceItem.FromUrl("https://origin.test/already"), CancellationToken.None);

        Assert.Equal(FileOutcome.Skipped, res.Outcome);
        Assert.Empty(fetcher.Calls);
        Assert.Equal(1, source.ReleaseCalls);
    }

    [Fact]
    public async Task Supervisor_returns_QuotaExhausted_when_stopOnQuota_is_true()
    {
        using var dir = new TempDir();
        string cfgPath = Path.Combine(dir.Path, "nwzl.json");
        File.WriteAllText(cfgPath, """
        {
          "shareId": "DEMO",
          "outDir": "downloads",
          "linksFile": "links.json",
          "stateFile": "nwzl_state.json",
          "eventsFile": "nwzl_events.jsonl",
          "statusFile": "status.json",
          "lanes": [{ "name": "direct", "kind": "direct", "proxy": "", "conns": 2, "enabled": true }]
        }
        """);
        File.WriteAllText(Path.Combine(dir.Path, "links.json"), """
        {
          "shareId": "DEMO",
          "files": [{ "id": "f1", "name": "clip.mp4", "size": 262144, "ancestors": ["anc"] }]
        }
        """);
        string accountsDir = Path.Combine(dir.Path, "accounts");
        Directory.CreateDirectory(accountsDir);
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.FromHours(8));
        File.WriteAllText(Path.Combine(accountsDir, "state.acct1.json"),
            """{"user_id":"acct1","device_id":"dev1","refresh_token":"rt1","access_token":"","expires_at":0}""");
        var pool = AccountPool.LoadFromDirectory(accountsDir);
        pool.MarkExhausted("acct1", "2026-12-29");
        pool.SaveStatus(Path.Combine(accountsDir, "accounts_status.json"));

        var cfg = NwzlConfig.Load(cfgPath);
        var monitor = new DownloadMonitor();
        monitor.AttachEventLog(new Nwzl.Core.Monitor.EventLog(cfg.ResolveEventsFile()));

        var sup = new Supervisor(
            cfg,
            monitor,
            accountsDir,
            _ => throw new InvalidOperationException("should not login when quota exhausted"),
            () => OneLane(),
            new FakeBlockFetcher(),
            now: () => now,
            chromeSync: _ => Array.Empty<string>(),
            stopOnQuota: true);

        int exit = await sup.RunAsync(CancellationToken.None);

        Assert.Equal(ExitCodes.QuotaExhausted, exit);
        Assert.Equal(SupervisorOutcome.QuotaExhausted, sup.LastOutcome);
        Assert.NotEqual(SupervisorOutcome.WaitingQuota, sup.LastOutcome);
        var snap = StatusFile.ReadSnapshot(cfg.ResolveStatusFile());
        Assert.NotNull(snap);
        Assert.Equal("quota_exhausted", snap!.State);
    }
}
