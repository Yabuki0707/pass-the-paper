using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Nwzl.Core.Common;
using Nwzl.Core.Download;
using Nwzl.Core.Lanes;
using Nwzl.Core.Monitor;

namespace Nwzl.Core.Tests;

public class BlockSchedulerTests
{
    private sealed class ManualClock : IClock
    {
        public TimeSpan Now { get; set; }
    }

    private static LaneRegistry Registry(params (string name, string ip)[] lanes)
    {
        var r = new LaneRegistry();
        foreach (var (name, ip) in lanes)
            r.Add(new LaneConfig(name, "usque", "http://127.0.0.1:1", ip, 2));
        return r;
    }

    [Fact]
    public async Task Downloads_all_blocks_across_lanes()
    {
        var size = 262144 * 4;
        var clock = new ManualClock();
        var reg = Registry(("a", "1.1.1.1"), ("b", "2.2.2.2"));
        var fetcher = new FakeBlockFetcher();
        var state = DownloadState.Create(size, 8);
        var buffer = new byte[size];

        var sched = new BlockScheduler(fetcher, reg, clock, new MemoryBlockTarget(buffer), maxAttemptsPerBlock: 3);
        await sched.RunAsync("http://x", state, CancellationToken.None);

        Assert.True(state.IsComplete);
        Assert.Equal(4, fetcher.Calls.Count);
    }

    [Fact]
    public async Task Skips_blocks_already_done()
    {
        var size = 262144 * 3;
        var clock = new ManualClock();
        var reg = Registry(("a", "1.1.1.1"));
        var fetcher = new FakeBlockFetcher();
        var state = DownloadState.Create(size, 4);
        state.MarkDone(1);
        var buffer = new byte[size];

        var sched = new BlockScheduler(fetcher, reg, clock, new MemoryBlockTarget(buffer), maxAttemptsPerBlock: 3);
        await sched.RunAsync("http://x", state, CancellationToken.None);

        Assert.True(state.IsComplete);
        Assert.Equal(2, fetcher.Calls.Count);
        Assert.DoesNotContain(fetcher.Calls, c => c.Contains(":262144-"));
    }

    [Fact]
    public async Task Failing_lane_retries_then_other_lane_finishes()
    {
        var size = 262144 * 4;
        var clock = new ManualClock();
        var reg = Registry(("bad", "1.1.1.1"), ("good", "2.2.2.2"));
        var fetcher = new FakeBlockFetcher
        {
            BeforeFetch = (lane, _, _) =>
            {
                if (lane == "bad") throw new FetchException(FetchErrorKind.Transient, "boom");
            },
        };
        var state = DownloadState.Create(size, 8);
        var buffer = new byte[size];

        var sched = new BlockScheduler(fetcher, reg, clock, new MemoryBlockTarget(buffer), maxAttemptsPerBlock: 3);
        await sched.RunAsync("http://x", state, CancellationToken.None);

        Assert.True(state.IsComplete);
        Assert.True(reg.Find("bad")!.Health.ConsecutiveFailures > 0);
    }

    [Fact]
    public async Task Throttled_lane_is_cooled_and_other_finishes()
    {
        var size = 262144 * 2;
        var clock = new ManualClock();
        var reg = Registry(("t", "1.1.1.1"), ("ok", "2.2.2.2"));
        var fetcher = new FakeBlockFetcher
        {
            BeforeFetch = (lane, _, _) =>
            {
                if (lane == "t") throw new FetchException(FetchErrorKind.Throttled, "403");
            },
        };
        var state = DownloadState.Create(size, 8);
        var buffer = new byte[size];

        var sched = new BlockScheduler(fetcher, reg, clock, new MemoryBlockTarget(buffer), maxAttemptsPerBlock: 3);
        await sched.RunAsync("http://x", state, CancellationToken.None);

        Assert.True(state.IsComplete);
        Assert.True(reg.Find("t")!.Health.ConsecutiveFailures > 0);
    }

    [Fact]
    public async Task Link_expired_stops_with_exception()
    {
        var size = 262144 * 2;
        var clock = new ManualClock();
        var reg = Registry(("a", "1.1.1.1"));
        var fetcher = new FakeBlockFetcher
        {
            BeforeFetch = (_, _, _) => throw new FetchException(FetchErrorKind.LinkExpired, "403"),
        };
        var state = DownloadState.Create(size, 2);
        var buffer = new byte[size];

        var sched = new BlockScheduler(fetcher, reg, clock, new MemoryBlockTarget(buffer), maxAttemptsPerBlock: 3);
        await Assert.ThrowsAsync<LinkExpiredException>(() => sched.RunAsync("http://x", state, CancellationToken.None));
        Assert.False(state.IsComplete);
    }

    [Fact]
    public async Task Progress_events_report_bytes_and_speed()
    {
        var size = 262144 * 2;
        var clock = new ManualClock();
        var reg = Registry(("a", "1.1.1.1"));
        var fetcher = new FakeBlockFetcher();
        var state = DownloadState.Create(size, 2);
        var buffer = new byte[size];
        var events = new List<DownloadProgress>();

        var sched = new BlockScheduler(fetcher, reg, clock, new MemoryBlockTarget(buffer), maxAttemptsPerBlock: 3);
        await sched.RunAsync("http://x", state, CancellationToken.None, events.Add);

        Assert.NotEmpty(events);
        var last = events[^1];
        Assert.Equal(size, last.BytesDone);
        Assert.Equal(size, last.TotalBytes);
        Assert.Equal(1.0, last.Percent, 3);
        Assert.Equal(2, last.DoneBlocks);
    }

    [Fact]
    public async Task Retry_limit_marks_block_failed_and_continues_others()
    {
        var size = 262144 * 2;
        var clock = new ManualClock();
        var reg = Registry(("a", "1.1.1.1"));
        var fetcher = new FakeBlockFetcher
        {
            BeforeFetch = (_, block, _) =>
            {
                if (block == 0) throw new FetchException(FetchErrorKind.Transient, "always");
            },
        };
        var state = DownloadState.Create(size, 2);
        var buffer = new byte[size];

        var sched = new BlockScheduler(fetcher, reg, clock, new MemoryBlockTarget(buffer), maxAttemptsPerBlock: 2);
        var ex = await Record.ExceptionAsync(() => sched.RunAsync("http://x", state, CancellationToken.None));
        Assert.IsType<BlocksFailedException>(ex);
        Assert.Equal(new[] { 1 }, state.Done.ToArray());
    }

    [Fact]
    public async Task Honors_dispatch_weight_and_prefers_fast_lane()
    {
        var size = 262144 * 12;
        var clock = new ManualClock();
        var reg = new LaneRegistry();
        reg.Add(new LaneConfig("fast", "usque", "http://127.0.0.1:1", "1.1.1.1", 1));
        reg.Add(new LaneConfig("slow", "usque", "http://127.0.0.1:2", "2.2.2.2", 1));

        // Push fast weight up and slow weight down.
        for (int i = 0; i < 10; i++)
        {
            reg.Find("fast")!.Health.RecordSuccess(TimeSpan.FromSeconds(i), TimeSpan.FromMilliseconds(50), 5_000_000);
            reg.Find("slow")!.Health.RecordFailure(TimeSpan.FromSeconds(i));
        }
        // Bring slow lane back to usable (HalfOpen) with a very low weight.
        clock.Now = TimeSpan.FromSeconds(60);

        var counts = new ConcurrentDictionary<string, int>();
        var fetcher = new FakeBlockFetcher
        {
            BeforeFetch = (lane, _, _) => counts.AddOrUpdate(lane, 1, (_, v) => v + 1),
        };
        var state = DownloadState.Create(size, 2);
        var buffer = new byte[size];

        var sched = new BlockScheduler(fetcher, reg, clock, new MemoryBlockTarget(buffer), maxAttemptsPerBlock: 3);
        await sched.RunAsync("http://x", state, CancellationToken.None);

        Assert.True(state.IsComplete);
        Assert.True(counts.GetValueOrDefault("fast") > counts.GetValueOrDefault("slow"),
            $"expected fast > slow, got fast={counts.GetValueOrDefault("fast")} slow={counts.GetValueOrDefault("slow")}");
    }

    [Fact]
    public async Task Pushes_throttle_cooling_and_recovery_to_monitor()
    {
        var size = 262144 * 4;
        var clock = new ManualClock();
        var reg = Registry(("t", "1.1.1.1"), ("ok", "2.2.2.2"));
        var monitor = new DownloadMonitor();
        monitor.RegisterLane("t");
        monitor.RegisterLane("ok");

        using var throttled = new ManualResetEventSlim(false);
        var fetcher = new FakeBlockFetcher
        {
            BeforeFetch = (lane, _, _) =>
            {
                if (lane == "t")
                {
                    throttled.Set();
                    throw new FetchException(FetchErrorKind.Throttled, "429");
                }
                throttled.Wait(TimeSpan.FromSeconds(2));
            },
        };
        var state = DownloadState.Create(size, 4);
        var buffer = new byte[size];

        var sched = new BlockScheduler(fetcher, reg, clock, new MemoryBlockTarget(buffer),
            maxAttemptsPerBlock: 3, monitor: monitor);
        await sched.RunAsync("http://x", state, CancellationToken.None);

        Assert.Equal(LaneStatus.Cooling, monitor.GetLaneStatus("t"));
        Assert.Equal(LaneStatus.Healthy, monitor.GetLaneStatus("ok"));
    }

    [Fact]
    public async Task Skips_disabled_lanes()
    {
        var size = 262144 * 2;
        var clock = new ManualClock();
        var reg = new LaneRegistry();
        reg.Add(new LaneConfig("disabled", "usque", "http://127.0.0.1:1", "1.1.1.1", 2, Enabled: false));
        reg.Add(new LaneConfig("enabled", "direct", "", "2.2.2.2", 1, Enabled: true));

        var fetcher = new FakeBlockFetcher();
        var state = DownloadState.Create(size, 4);
        var buffer = new byte[size];

        var sched = new BlockScheduler(fetcher, reg, clock, new MemoryBlockTarget(buffer), maxAttemptsPerBlock: 3);
        await sched.RunAsync("http://x", state, CancellationToken.None);

        Assert.True(state.IsComplete);
        Assert.All(fetcher.Calls, c => Assert.StartsWith("enabled:", c));
    }
}

public class HttpBlockFetcherTests
{
    private sealed class SlowChunkStream : Stream
    {
        private readonly int _chunkCount;
        private readonly int _chunkSize;
        private readonly int _delayMs;
        private readonly bool _stallAfterFirst;
        private int _sent;

        public SlowChunkStream(int chunkCount, int chunkSize, int delayMs, bool stallAfterFirst = false)
        {
            _chunkCount = chunkCount;
            _chunkSize = chunkSize;
            _delayMs = delayMs;
            _stallAfterFirst = stallAfterFirst;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent >= _chunkCount) return 0;
            int wait = (_stallAfterFirst && _sent >= 1) ? _delayMs * 10 : _delayMs;
            await Task.Delay(wait, cancellationToken);
            int n = Math.Min(_chunkSize, buffer.Length);
            buffer.Span[..n].Fill((byte)'x');
            _sent++;
            return n;
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _fn;
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_fn(request));
    }

    [Fact]
    public async Task Slow_continuous_stream_exceeding_per_read_timeout_succeeds()
    {
        // 10 chunks * 140ms = 1400ms total > 1000ms per-read idle timeout (860ms jitter headroom under parallel load).
        const int chunkSize = 1024;
        const int chunkCount = 10;
        long total = chunkSize * chunkCount;
        var lane = new Lane(new LaneConfig("slow-ok", "direct", "", null, 1));
        using var fetcher = new HttpBlockFetcher(
            connectTimeout: TimeSpan.FromSeconds(2),
            readTimeout: TimeSpan.FromMilliseconds(1000),
            headersTimeout: TimeSpan.FromSeconds(2),
            handlerFactory: _ => new StubHandler(_ =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new StreamContent(new SlowChunkStream(chunkCount, chunkSize, delayMs: 140)),
                };
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, total - 1, total);
                return resp;
            }));

        long got = 0;
        await fetcher.FetchAsync("http://dl.example/file", lane, 0, total - 1, c => got += c.Length, CancellationToken.None);

        Assert.Equal(total, got);
    }

    [Fact]
    public async Task Stalled_stream_fails_with_transient_idle_timeout()
    {
        const int chunkSize = 1024;
        const int chunkCount = 3;
        long total = chunkSize * chunkCount;
        var lane = new Lane(new LaneConfig("stalled", "direct", "", null, 1));
        using var fetcher = new HttpBlockFetcher(
            connectTimeout: TimeSpan.FromSeconds(2),
            readTimeout: TimeSpan.FromMilliseconds(250),
            headersTimeout: TimeSpan.FromSeconds(2),
            handlerFactory: _ => new StubHandler(_ =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new StreamContent(new SlowChunkStream(chunkCount, chunkSize, delayMs: 50, stallAfterFirst: true)),
                };
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, total - 1, total);
                return resp;
            }));

        var ex = await Assert.ThrowsAsync<FetchException>(() =>
            fetcher.FetchAsync("http://dl.example/file", lane, 0, total - 1, _ => { }, CancellationToken.None));

        Assert.Equal(FetchErrorKind.Transient, ex.Kind);
    }

    [Theory]
    [InlineData(500, FetchErrorKind.ServerError)]
    [InlineData(502, FetchErrorKind.ServerError)]
    [InlineData(503, FetchErrorKind.ServerError)]
    [InlineData(504, FetchErrorKind.ServerError)]
    [InlineData(429, FetchErrorKind.Throttled)]
    public async Task Distinguishes_5xx_server_error_from_429_throttling(int status, FetchErrorKind expected)
    {
        var lane = new Lane(new LaneConfig("l", "direct", "", null, 1));
        using var fetcher = new HttpBlockFetcher(
            handlerFactory: _ => new StubHandler(_ => new HttpResponseMessage((HttpStatusCode)status)));

        var ex = await Assert.ThrowsAsync<FetchException>(() =>
            fetcher.FetchAsync("http://dl.example/file", lane, 0, 1023, _ => { }, CancellationToken.None));

        Assert.Equal(expected, ex.Kind);
    }
}
