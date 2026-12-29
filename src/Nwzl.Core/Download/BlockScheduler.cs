using System.Collections.Concurrent;
using Nwzl.Core.Common;
using Nwzl.Core.Lanes;
using Nwzl.Core.Monitor;

namespace Nwzl.Core.Download;

/// <summary>
/// Multi-lane block scheduler: distributes pending blocks across enabled primary lanes,
/// honors LaneHealth.DispatchWeight via active-slot scaling and pacing backoff,
/// classifies failures (Transient/ServerError requeue, Throttled cools lane, LinkExpired aborts file),
/// and pushes live lane health updates to DownloadMonitor.
/// </summary>
public sealed class BlockScheduler
{
    private readonly IBlockFetcher _fetcher;
    private readonly LaneRegistry _registry;
    private readonly IClock _clock;
    private readonly IBlockTarget _target;
    private readonly int _maxAttemptsPerBlock;
    private readonly DownloadMonitor? _monitor;

    public BlockScheduler(IBlockFetcher fetcher, LaneRegistry registry, IClock clock, IBlockTarget target,
        int maxAttemptsPerBlock = 6, DownloadMonitor? monitor = null)
    {
        _fetcher = fetcher;
        _registry = registry;
        _clock = clock;
        _target = target;
        _maxAttemptsPerBlock = Math.Max(1, maxAttemptsPerBlock);
        _monitor = monitor;
    }

    public Task RunAsync(string url, DownloadState state, CancellationToken ct,
        Action<DownloadProgress>? onProgress = null)
        => RunAsync(url, state, headers: null, ct, onProgress);

    public async Task RunAsync(string url, DownloadState state,
        IReadOnlyDictionary<string, string>? headers,
        CancellationToken ct, Action<DownloadProgress>? onProgress = null)
    {
        var queue = new BlockingCollection<int>();
        foreach (var i in state.Pending) queue.Add(i);
        if (queue.Count == 0) { queue.CompleteAdding(); return; }

        int outstanding = queue.Count;
        var attempts = new ConcurrentDictionary<int, int>();
        var failed = new ConcurrentDictionary<int, bool>();
        var activeByLane = new ConcurrentDictionary<string, int>();
        var speed = new SpeedMeter();
        long bytesDone = BytesDone(state);
        object reportLock = new();
        var linkExpired = new Flag();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var primaryLanes = _registry.Groups
            .Select(g => g.Primary)
            .Where(l => l.Config.Enabled)
            .ToArray();
        if (primaryLanes.Length == 0)
            throw new BlocksFailedException(state.Pending.ToArray());

        void SyncLaneStatus(Lane lane)
        {
            _monitor?.SetLaneState(lane.Name, lane.Health.StatusAt(_clock.Now), lane.Health.DispatchWeight);
        }

        void CompleteOne()
        {
            if (Interlocked.Decrement(ref outstanding) == 0)
            {
                try { queue.CompleteAdding(); } catch (ObjectDisposedException) { }
            }
        }

        void Report()
        {
            lock (reportLock)
            {
                onProgress?.Invoke(new DownloadProgress(
                    Interlocked.Read(ref bytesDone), state.Size, state.DoneCount, state.BlockCount,
                    speed.RateAt(_clock.Now)));
            }
        }

        void Requeue(int idx)
        {
            try
            {
                if (!queue.IsAddingCompleted) queue.Add(idx);
            }
            catch (InvalidOperationException) { }
        }

        (int BackoffMs, bool SlotLimited) ComputeWeightPacing(Lane lane, int maxConns)
        {
            var now = _clock.Now;
            double myWeight = lane.Health.DispatchWeight;
            double maxUsableWeight = myWeight;
            int usableCount = 0;
            bool hasHigherWeightPeer = false;

            foreach (var peer in primaryLanes)
            {
                if (!peer.Health.IsUsable(now)) continue;
                usableCount++;
                double pw = peer.Health.DispatchWeight;
                if (pw > maxUsableWeight) maxUsableWeight = pw;
                if (peer.Name != lane.Name && pw > myWeight + 0.001)
                    hasHigherWeightPeer = true;
            }

            if (usableCount <= 1 || !hasHigherWeightPeer || maxUsableWeight <= 0)
                return (0, false);

            double ratio = Math.Clamp(myWeight / maxUsableWeight, LaneHealth.MinWeight / maxUsableWeight, 1.0);
            int allowedSlots = Math.Max(1, (int)Math.Ceiling(maxConns * ratio));
            int currentActive = activeByLane.GetValueOrDefault(lane.Name, 0);
            bool slotLimited = currentActive >= allowedSlots;
            int backoffMs = ratio < 0.85
                ? (int)Math.Clamp((1.0 - ratio) * 200.0, 10.0, 200.0)
                : 0;
            return (backoffMs, slotLimited);
        }

        async Task Worker(Lane lane, int maxConns)
        {
            while (!cts.IsCancellationRequested)
            {
                var now = _clock.Now;
                if (!lane.Health.IsUsable(now))
                {
                    SyncLaneStatus(lane);
                    if (queue.IsCompleted) return;
                    try { await Task.Delay(300, cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                    continue;
                }

                // Publish recovery (e.g. Cooling -> HalfOpen) as soon as cooldown expires.
                if (lane.Health.StatusAt(now) == LaneStatus.HalfOpen)
                    SyncLaneStatus(lane);

                var (backoffMs, slotLimited) = ComputeWeightPacing(lane, maxConns);
                if (slotLimited)
                {
                    if (queue.IsCompleted) return;
                    try { await Task.Delay(Math.Max(25, backoffMs), cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }
                if (backoffMs > 0)
                {
                    if (queue.IsCompleted) return;
                    try { await Task.Delay(backoffMs, cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                }

                int idx;
                try
                {
                    if (!queue.TryTake(out idx, 200, cts.Token))
                    {
                        if (queue.IsCompleted) return;
                        continue;
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (ObjectDisposedException) { return; }

                if (state.IsDone(idx) || failed.ContainsKey(idx)) { CompleteOne(); continue; }

                int att = attempts.AddOrUpdate(idx, 1, (_, v) => v + 1);
                if (att > _maxAttemptsPerBlock)
                {
                    failed[idx] = true;
                    CompleteOne();
                    continue;
                }

                var (start, end) = BlockPlanner.BlockRange(state.Size, state.BlockSize, idx);
                long total = end - start + 1;
                long written = 0;
                var t0 = _clock.Now;
                activeByLane.AddOrUpdate(lane.Name, 1, (_, v) => v + 1);
                try
                {
                    await _fetcher.FetchAsync(url, lane, start, end, headers, chunk =>
                    {
                        _target.WriteAt(start + written, chunk.Span);
                        written += chunk.Length;
                        Interlocked.Add(ref bytesDone, chunk.Length);
                        speed.Add(chunk.Length, _clock.Now);
                    }, cts.Token).ConfigureAwait(false);

                    if (written != total)
                        throw new FetchException(FetchErrorKind.RangeMismatch, $"short block {idx}: {written}/{total}");

                    state.MarkDone(idx);
                    double secs = Math.Max(0.001, (_clock.Now - t0).TotalSeconds);
                    lane.Health.RecordSuccess(_clock.Now, _clock.Now - t0, total / secs);
                    SyncLaneStatus(lane);
                    CompleteOne();
                    Report();
                }
                catch (FetchException fex)
                {
                    lane.Health.RecordFailure(_clock.Now);
                    lane.Health.NoteErrorKind(fex.Kind.ToString());
                    if (fex.Kind == FetchErrorKind.LinkExpired)
                    {
                        SyncLaneStatus(lane);
                        linkExpired.Set();
                        cts.Cancel();
                        return;
                    }
                    Requeue(idx);
                    if (fex.Kind == FetchErrorKind.Throttled)
                        lane.Health.ForceCooldown(_clock.Now);
                    SyncLaneStatus(lane);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception)
                {
                    lane.Health.RecordFailure(_clock.Now);
                    SyncLaneStatus(lane);
                    Requeue(idx);
                }
                finally
                {
                    activeByLane.AddOrUpdate(lane.Name, 0, (_, v) => Math.Max(0, v - 1));
                }
            }
        }

        var tasks = new List<Task>();
        foreach (var lane in primaryLanes)
        {
            int conns = Math.Max(1, lane.Config.Conns);
            SyncLaneStatus(lane);
            for (int i = 0; i < conns; i++) tasks.Add(Task.Run(() => Worker(lane, conns), CancellationToken.None));
        }

        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch (OperationCanceledException) { }

        if (linkExpired.IsSet) throw new LinkExpiredException("link expired during download");
        if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
        if (!state.IsComplete)
            throw new BlocksFailedException(state.Pending.ToArray());
        _target.Flush();
        Report();
    }

    private static long BytesDone(DownloadState state)
    {
        long n = 0;
        foreach (int i in state.Done)
        {
            long start = (long)i * state.BlockSize;
            n += Math.Min(state.BlockSize, state.Size - start);
        }
        return n;
    }

    private sealed class Flag
    {
        private int _v;
        public void Set() => Interlocked.Exchange(ref _v, 1);
        public bool IsSet => Volatile.Read(ref _v) == 1;
    }
}
