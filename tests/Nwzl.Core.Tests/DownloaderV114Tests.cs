using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Nwzl.Core.Common;
using Nwzl.Core.Download;
using Nwzl.Core.Lanes;
using Nwzl.Core.Pipeline;
using Nwzl.Core.Sources;

namespace Nwzl.Core.Tests;

public sealed class DownloaderV114Tests
{
    private sealed class ManualClock : IClock
    {
        public TimeSpan Now { get; set; }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _fn;
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_fn(request));
    }

    private sealed class HeaderCapturingFetcher : IBlockFetcher
    {
        public List<(string Url, string Lane, IReadOnlyDictionary<string, string>? Headers)> RangeCalls { get; } = new();
        public List<(string Url, string Lane, IReadOnlyDictionary<string, string>? Headers)> StreamCalls { get; } = new();
        public Action<string, Lane, IReadOnlyDictionary<string, string>?, Action<ReadOnlyMemory<byte>>>? OnRange { get; set; }
        public Action<string, Lane, IReadOnlyDictionary<string, string>?, Action<ReadOnlyMemory<byte>>>? OnStream { get; set; }

        public Task FetchAsync(string url, Lane lane, long start, long end,
            Action<ReadOnlyMemory<byte>> onChunk, CancellationToken ct)
            => FetchAsync(url, lane, start, end, null, onChunk, ct);

        public Task FetchAsync(string url, Lane lane, long start, long end,
            IReadOnlyDictionary<string, string>? headers,
            Action<ReadOnlyMemory<byte>> onChunk, CancellationToken ct)
        {
            lock (RangeCalls) RangeCalls.Add((url, lane.Name, headers));
            if (OnRange is not null)
            {
                OnRange(url, lane, headers, onChunk);
                return Task.CompletedTask;
            }
            onChunk(new byte[end - start + 1]);
            return Task.CompletedTask;
        }

        public Task FetchStreamAsync(string url, Lane lane,
            IReadOnlyDictionary<string, string>? headers,
            Action<ReadOnlyMemory<byte>> onChunk, CancellationToken ct)
        {
            lock (StreamCalls) StreamCalls.Add((url, lane.Name, headers));
            if (OnStream is not null)
            {
                OnStream(url, lane, headers, onChunk);
                return Task.CompletedTask;
            }
            onChunk(Encoding.UTF8.GetBytes("hello-stream"));
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }

    private sealed class StubDownloadSource : IDownloadSource
    {
        public string Name => "stub";
        public string Kind => "external";
        public int RefreshCalls { get; private set; }
        public int ReleaseCalls { get; private set; }
        public Func<SourceItem, ResolvedDownload> OnResolve { get; set; } =
            item => new ResolvedDownload("https://cdn.example.invalid/file", item.Name, item.Size);
        public Func<SourceItem, ResolvedDownload, ResolvedDownload?> OnRefresh { get; set; } =
            (_, prev) => prev;

        public bool CanHandle(string input) => true;

        public Task<ResolvedDownload> ResolveAsync(SourceItem item, CancellationToken ct = default)
            => Task.FromResult(OnResolve(item));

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

    private static LaneRegistry Lanes(params string[] names)
    {
        var r = new LaneRegistry();
        foreach (var n in names)
            r.Add(new LaneConfig(n, "direct", "", null, 1));
        return r;
    }

    [Fact]
    public async Task HttpBlockFetcher_forwards_sanitized_headers_and_overrides_user_agent_without_duplication()
    {
        HttpRequestMessage? captured = null;
        var payload = new byte[128];
        Array.Fill(payload, (byte)0x5A);
        var lane = new Lane(new LaneConfig("l1", "direct", "", null, 1));

        using var fetcher = new HttpBlockFetcher(handlerFactory: _ => new StubHandler(req =>
        {
            captured = req;
            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(payload),
            };
            resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, payload.Length - 1, 1024);
            return resp;
        }));

        var headers = new Dictionary<string, string>
        {
            ["Referer"] = "https://origin.example.invalid/page",
            ["Cookie"] = "sid=fake_cookie_val",
            ["User-Agent"] = "CustomAgent/1.0",
            ["Range"] = "bytes=999-1000",
            ["Host"] = "evil.example.invalid",
            ["Content-Length"] = "999999",
            ["X-Evil"] = "ok\r\nInjected: bad",
            ["X-Bad\nName"] = "val",
            ["X-Blank"] = "   ",
        };

        var got = new MemoryStream();
        await fetcher.FetchAsync("https://cdn.example.invalid/item.bin", lane, 0, payload.Length - 1, headers,
            chunk => got.Write(chunk.Span), CancellationToken.None);

        Assert.Equal(payload, got.ToArray());
        Assert.NotNull(captured);
        Assert.Equal("bytes=0-127", captured!.Headers.Range?.ToString());
        Assert.Equal("https://origin.example.invalid/page", captured.Headers.GetValues("Referer").Single());
        Assert.Equal("sid=fake_cookie_val", captured.Headers.GetValues("Cookie").Single());
        Assert.Equal("CustomAgent/1.0", captured.Headers.GetValues("User-Agent").Single());
        Assert.False(captured.Headers.Contains("Host"));
        Assert.False(captured.Headers.Contains("X-Evil"));
        Assert.Null(captured.Content);
        Assert.Equal("identity", captured.Headers.GetValues("Accept-Encoding").Single());
    }

    [Fact]
    public async Task HttpBlockFetcher_applies_default_user_agent_when_not_supplied()
    {
        HttpRequestMessage? captured = null;
        var lane = new Lane(new LaneConfig("l1", "direct", "", null, 1));
        using var fetcher = new HttpBlockFetcher(handlerFactory: _ => new StubHandler(req =>
        {
            captured = req;
            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(new byte[16]),
            };
            resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 15, 16);
            return resp;
        }));

        await fetcher.FetchAsync("https://cdn.example.invalid/item.bin", lane, 0, 15, null, _ => { }, CancellationToken.None);

        Assert.NotNull(captured);
        string ua = captured!.Headers.UserAgent.ToString();
        Assert.Contains("Chrome/", ua);
        Assert.Single(captured.Headers.UserAgent, p => p.Product?.Name == "Chrome");
    }

    [Fact]
    public async Task HttpBlockFetcher_FetchStreamAsync_downloads_200_ok_without_range_header()
    {
        HttpRequestMessage? captured = null;
        byte[] expected = Encoding.UTF8.GetBytes("sequential-stream-payload");
        var lane = new Lane(new LaneConfig("l1", "direct", "", null, 1));

        using var fetcher = new HttpBlockFetcher(handlerFactory: _ => new StubHandler(req =>
        {
            captured = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(expected),
            };
        }));

        var headers = new Dictionary<string, string>
        {
            ["Referer"] = "https://pan.example.invalid/",
            ["Cookie"] = "token=fake_stream_cookie",
            ["User-Agent"] = "StreamClient/2.0",
        };
        var outBuf = new MemoryStream();
        await fetcher.FetchStreamAsync("https://cdn.example.invalid/stream.bin", lane, headers,
            chunk => outBuf.Write(chunk.Span), CancellationToken.None);

        Assert.Equal(expected, outBuf.ToArray());
        Assert.NotNull(captured);
        Assert.Null(captured!.Headers.Range);
        Assert.Equal("https://pan.example.invalid/", captured.Headers.GetValues("Referer").Single());
        Assert.Equal("token=fake_stream_cookie", captured.Headers.GetValues("Cookie").Single());
        Assert.Equal("StreamClient/2.0", captured.Headers.GetValues("User-Agent").Single());
    }

    [Fact]
    public async Task HttpBlockFetcher_FetchStreamAsync_accepts_206_starting_at_zero_and_rejects_nonzero_offset()
    {
        byte[] expected = Encoding.UTF8.GetBytes("partial-from-zero");
        var lane = new Lane(new LaneConfig("l1", "direct", "", null, 1));

        using var okFetcher = new HttpBlockFetcher(handlerFactory: _ => new StubHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(expected),
            };
            resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, expected.Length - 1, expected.Length);
            return resp;
        }));
        var buf = new MemoryStream();
        await okFetcher.FetchStreamAsync("https://cdn.example.invalid/s", lane, null, c => buf.Write(c.Span), CancellationToken.None);
        Assert.Equal(expected, buf.ToArray());

        using var badFetcher = new HttpBlockFetcher(handlerFactory: _ => new StubHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(expected),
            };
            resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(10, 10 + expected.Length - 1, 100);
            return resp;
        }));
        var ex = await Assert.ThrowsAsync<FetchException>(() =>
            badFetcher.FetchStreamAsync("https://cdn.example.invalid/s", lane, null, _ => { }, CancellationToken.None));
        Assert.Equal(FetchErrorKind.RangeMismatch, ex.Kind);
    }

    [Theory]
    [InlineData(401, "", FetchErrorKind.LinkExpired)]
    [InlineData(403, "11", FetchErrorKind.LinkExpired)]
    [InlineData(403, "99", FetchErrorKind.Throttled)]
    [InlineData(429, "", FetchErrorKind.Throttled)]
    [InlineData(503, "", FetchErrorKind.ServerError)]
    public async Task HttpBlockFetcher_FetchStreamAsync_classifies_errors_and_never_leaks_secrets(
        int status, string errDesc, FetchErrorKind expectedKind)
    {
        const string secretCookie = "session=DO_NOT_LEAK_COOKIE_VAL";
        const string secretAuth = "Bearer DO_NOT_LEAK_BEARER_VAL";
        var lane = new Lane(new LaneConfig("l1", "direct", "", null, 1));

        using var fetcher = new HttpBlockFetcher(handlerFactory: _ => new StubHandler(_ =>
        {
            var resp = new HttpResponseMessage((HttpStatusCode)status);
            if (!string.IsNullOrEmpty(errDesc))
                resp.Headers.TryAddWithoutValidation("x-xos-err-desc", errDesc);
            return resp;
        }));

        var headers = new Dictionary<string, string>
        {
            ["Cookie"] = secretCookie,
            ["Authorization"] = secretAuth,
        };

        var ex = await Assert.ThrowsAsync<FetchException>(() =>
            fetcher.FetchStreamAsync("https://cdn.example.invalid/secret.bin", lane, headers, _ => { }, CancellationToken.None));

        Assert.Equal(expectedKind, ex.Kind);
        Assert.DoesNotContain(secretCookie, ex.Message);
        Assert.DoesNotContain(secretAuth, ex.Message);
        Assert.DoesNotContain("DO_NOT_LEAK_COOKIE_VAL", ex.Message);
        Assert.DoesNotContain("DO_NOT_LEAK_BEARER_VAL", ex.Message);
    }

    [Fact]
    public async Task BlockScheduler_forwards_headers_to_fetcher()
    {
        var fetcher = new HeaderCapturingFetcher();
        var headers = new Dictionary<string, string> { ["Referer"] = "https://ref.example.invalid/" };
        var state = DownloadState.Create(262144 * 2, 2);
        var buf = new byte[262144 * 2];
        var sched = new BlockScheduler(fetcher, Lanes("a"), new ManualClock(), new MemoryBlockTarget(buf));

        await sched.RunAsync("https://cdn.example.invalid/x.bin", state, headers, CancellationToken.None);

        Assert.Equal(2, fetcher.RangeCalls.Count);
        Assert.All(fetcher.RangeCalls, c => Assert.Same(headers, c.Headers));
    }

    [Fact]
    public async Task FilePipeline_forwards_headers_and_picks_up_refreshed_headers_for_ranged_downloads()
    {
        using var dir = new TempDir();
        var initialHeaders = new Dictionary<string, string> { ["Cookie"] = "v=1" };
        var refreshedHeaders = new Dictionary<string, string> { ["Cookie"] = "v=2" };
        int call = 0;

        var fetcher = new HeaderCapturingFetcher
        {
            OnRange = (url, _, _, onChunk) =>
            {
                if (Interlocked.Increment(ref call) == 1)
                    throw new FetchException(FetchErrorKind.LinkExpired, "HTTP 401");
                onChunk(new byte[262144]);
            },
        };

        var source = new StubDownloadSource
        {
            OnResolve = _ => new ResolvedDownload("https://cdn.example.invalid/old", "ranged.mp4", 262144, SupportsRange: true, Headers: initialHeaders),
            OnRefresh = (_, prev) => prev with { Url = "https://cdn.example.invalid/new", Headers = refreshedHeaders },
        };

        var pipeline = new FilePipeline(fetcher, new PipelineState(dir.Path), dir.Path, Lanes("a"));
        var res = await pipeline.ProcessSourceItemAsync(source, SourceItem.FromUrl("https://origin.example.invalid/r"), CancellationToken.None);

        Assert.Equal(FileOutcome.Done, res.Outcome);
        Assert.Equal(1, source.RefreshCalls);
        Assert.Contains(fetcher.RangeCalls, c => c.Url == "https://cdn.example.invalid/old" && c.Headers?["Cookie"] == "v=1");
        Assert.Contains(fetcher.RangeCalls, c => c.Url == "https://cdn.example.invalid/new" && c.Headers?["Cookie"] == "v=2");
    }

    [Fact]
    public async Task FilePipeline_downloads_non_range_stream_with_known_and_unknown_size()
    {
        using var dir = new TempDir();
        byte[] knownData = Encoding.UTF8.GetBytes("known-size-content-12345");
        byte[] unknownData = Encoding.UTF8.GetBytes("unknown-length-stream-payload");

        var fetcher = new HeaderCapturingFetcher
        {
            OnStream = (url, _, _, onChunk) =>
            {
                byte[] data = url.EndsWith("/known", StringComparison.Ordinal) ? knownData : unknownData;
                onChunk(data.AsMemory(0, 5));
                onChunk(data.AsMemory(5));
            },
        };

        var knownSource = new StubDownloadSource
        {
            OnResolve = _ => new ResolvedDownload("https://cdn.example.invalid/known", "known.bin", knownData.Length, SupportsRange: false, Handle: "hk"),
        };
        var unknownSource = new StubDownloadSource
        {
            OnResolve = _ => new ResolvedDownload("https://cdn.example.invalid/unknown", "unknown.bin", 0, SupportsRange: false, Handle: "hu"),
        };

        var state = new PipelineState(dir.Path);
        var pipeline = new FilePipeline(fetcher, state, dir.Path, Lanes("l1"));

        var r1 = await pipeline.ProcessSourceItemAsync(knownSource, SourceItem.FromUrl("https://origin.example.invalid/k"), CancellationToken.None);
        var r2 = await pipeline.ProcessSourceItemAsync(unknownSource, SourceItem.FromUrl("https://origin.example.invalid/u"), CancellationToken.None);

        Assert.Equal(FileOutcome.Done, r1.Outcome);
        Assert.Equal(FileOutcome.Done, r2.Outcome);
        Assert.Equal(knownData, File.ReadAllBytes(Path.Combine(dir.Path, "known.bin")));
        Assert.Equal(unknownData, File.ReadAllBytes(Path.Combine(dir.Path, "unknown.bin")));
        Assert.Equal(1, knownSource.ReleaseCalls);
        Assert.Equal(1, unknownSource.ReleaseCalls);
        Assert.Empty(Directory.GetFiles(dir.Path, "*.nwzl_stream.tmp"));
    }

    [Fact]
    public async Task FilePipeline_non_range_truncated_stream_fails_and_cleans_temp_file()
    {
        using var dir = new TempDir();
        var fetcher = new HeaderCapturingFetcher
        {
            OnStream = (_, _, _, onChunk) => onChunk(new byte[10]), // expected 50
        };
        var source = new StubDownloadSource
        {
            OnResolve = _ => new ResolvedDownload("https://cdn.example.invalid/trunc", "trunc.bin", 50, SupportsRange: false),
        };
        var pipeline = new FilePipeline(fetcher, new PipelineState(dir.Path), dir.Path, Lanes("l1"), maxAttemptsPerBlock: 2);

        var res = await pipeline.ProcessSourceItemAsync(source, SourceItem.FromUrl("https://origin.example.invalid/t"), CancellationToken.None);

        Assert.Equal(FileOutcome.Failed, res.Outcome);
        Assert.False(File.Exists(Path.Combine(dir.Path, "trunc.bin")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "trunc.bin.nwzl_stream.tmp")));
    }

    [Fact]
    public async Task FilePipeline_non_range_rotates_past_throttled_lane_and_retries_on_link_expired()
    {
        using var dir = new TempDir();
        byte[] payload = Encoding.UTF8.GetBytes("recovered-stream-bytes");
        var clock = new ManualClock();
        int okLaneCalls = 0;

        var fetcher = new HeaderCapturingFetcher
        {
            OnStream = (url, lane, headers, onChunk) =>
            {
                if (lane.Name == "bad")
                    throw new FetchException(FetchErrorKind.Throttled, "HTTP 429");

                if (Interlocked.Increment(ref okLaneCalls) == 1)
                    throw new FetchException(FetchErrorKind.LinkExpired, "HTTP 401");

                Assert.Equal("https://cdn.example.invalid/refreshed", url);
                Assert.Equal("v=refreshed", headers?["Cookie"]);
                onChunk(payload);
            },
        };

        var source = new StubDownloadSource
        {
            OnResolve = _ => new ResolvedDownload("https://cdn.example.invalid/initial", "recover.bin", payload.Length, SupportsRange: false,
                Headers: new Dictionary<string, string> { ["Cookie"] = "v=initial" }),
            OnRefresh = (_, prev) => prev with
            {
                Url = "https://cdn.example.invalid/refreshed",
                Headers = new Dictionary<string, string> { ["Cookie"] = "v=refreshed" },
            },
        };

        var lanes = Lanes("bad", "ok");
        var pipeline = new FilePipeline(fetcher, new PipelineState(dir.Path), dir.Path, lanes, clock: clock);

        var res = await pipeline.ProcessSourceItemAsync(source, SourceItem.FromUrl("https://origin.example.invalid/rec"), CancellationToken.None);

        Assert.Equal(FileOutcome.Done, res.Outcome);
        Assert.Equal(1, source.RefreshCalls);
        Assert.Equal(payload, File.ReadAllBytes(Path.Combine(dir.Path, "recover.bin")));
        Assert.Equal(LaneStatus.Cooling, lanes.Find("bad")!.Health.StatusAt(clock.Now));
        Assert.Equal(LaneStatus.Healthy, lanes.Find("ok")!.Health.StatusAt(clock.Now));
    }

    [Fact]
    public async Task FilePipeline_ProcessSourceItemAsync_skips_when_rename_map_matches_existing_file()
    {
        using var dir = new TempDir();
        string outDir = Path.Combine(dir.Path, "SeriesX");
        Directory.CreateDirectory(outDir);
        const int size = 4096;
        File.WriteAllBytes(Path.Combine(outDir, "SeriesX Ep01 Renamed.mp4"), new byte[size]);

        string renamePath = Path.Combine(dir.Path, "rename-log.json");
        File.WriteAllText(renamePath, """
        {"entries":[
          {"old":"SeriesX/raw_clip.mp4","new":"SeriesX/SeriesX Ep01 Renamed.mp4"}
        ]}
        """);
        var renameMap = RenameMap.Load(renamePath);
        var fetcher = new HeaderCapturingFetcher();
        var source = new StubDownloadSource
        {
            OnResolve = _ => new ResolvedDownload("https://cdn.example.invalid/raw", "raw_clip.mp4", size, SupportsRange: true, Handle: "h-ren"),
        };

        var pipeline = new FilePipeline(fetcher, new PipelineState(dir.Path), outDir, Lanes("l1"), renameMap: renameMap);
        var res = await pipeline.ProcessSourceItemAsync(source, SourceItem.FromUrl("https://origin.example.invalid/raw"), CancellationToken.None);

        Assert.Equal(FileOutcome.Skipped, res.Outcome);
        Assert.Empty(fetcher.RangeCalls);
        Assert.Empty(fetcher.StreamCalls);
        Assert.Equal(1, source.ReleaseCalls);
    }
}
