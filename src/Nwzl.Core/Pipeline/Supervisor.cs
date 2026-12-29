using Nwzl.Core.Accounts;
using Nwzl.Core.Common;
using Nwzl.Core.Config;
using Nwzl.Core.Download;
using Nwzl.Core.Lanes;
using Nwzl.Core.Monitor;
using Nwzl.Core.PikPak;

namespace Nwzl.Core.Pipeline;

public enum SupervisorOutcome
{
    None,
    Completed,
    Stopped,
    Interrupted,
    Locked,
    AuthExpired,
    WaitingQuota,
    QuotaExhausted,
    PartialFailure,
}

/// <summary>
/// Process-level supervisor:
/// acquires single-instance lock, loads account pool and links, runs FilePipeline,
/// handles auth expiry (Chrome sync + rotation or clean exit), quota rotation, orphan cleanup,
/// graceful stop.flag polling, and atomic status.json updates.
/// </summary>
public sealed class Supervisor
{
    private readonly NwzlConfig _cfg;
    private readonly DownloadMonitor _monitor;
    private readonly string _accountsDir;
    private readonly Func<Account, PikPakClient> _clientFactory;
    private readonly Func<LaneRegistry> _registryFactory;
    private readonly IBlockFetcher _fetcher;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<string, IReadOnlyList<string>> _chromeSync;
    private readonly int _maxAttemptsPerBlock;
    private readonly bool _stopOnQuota;
    private readonly IClock _clock = new SystemClock();

    public int LastExitCode { get; private set; }
    public SupervisorOutcome LastOutcome { get; private set; }

    public Supervisor(NwzlConfig cfg, DownloadMonitor monitor, string accountsDir,
        Func<Account, PikPakClient> clientFactory, Func<LaneRegistry> registryFactory,
        IBlockFetcher fetcher, Func<DateTimeOffset>? now = null,
        Func<string, IReadOnlyList<string>>? chromeSync = null,
        int maxAttemptsPerBlock = 12,
        bool stopOnQuota = false)
    {
        _cfg = cfg;
        _monitor = monitor;
        _accountsDir = accountsDir;
        _clientFactory = clientFactory;
        _registryFactory = registryFactory;
        _fetcher = fetcher;
        _now = now ?? (() => DateTimeOffset.Now);
        _chromeSync = chromeSync ?? (dir => ChromeAccountSync.SyncInto(dir));
        _maxAttemptsPerBlock = Math.Max(1, maxAttemptsPerBlock);
        _stopOnQuota = stopOnQuota;
    }

    private static string BeijingDate(DateTimeOffset now)
        => now.ToUniversalTime().AddHours(8).ToString("yyyy-MM-dd");

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var lockPath = _cfg.ResolveLockFile();
        using var inst = SingleInstanceLock.TryAcquire(lockPath);
        if (inst is null)
        {
            _monitor.Event("ERROR", "another nwzl instance holds " + lockPath, eventType: "lock_held");
            return Finish(ExitCodes.Locked, SupervisorOutcome.Locked);
        }

        var statusPath = _cfg.ResolveStatusFile();
        var stopFlagPath = _cfg.ResolveStopFlagFile();
        bool stopFlagTriggered = false;
        using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var pumpDoneCts = new CancellationTokenSource();

        var pump = Task.Run(async () =>
        {
            long ticks = 0;
            while (!pumpDoneCts.IsCancellationRequested)
            {
                if (!stopFlagTriggered && File.Exists(stopFlagPath))
                {
                    stopFlagTriggered = true;
                    _monitor.Event("INFO", "stop flag detected, shutting down gracefully", eventType: "stop_requested");
                    stopCts.Cancel();
                }

                if (ticks % 4 == 0)
                    WriteStatusAtomic(statusPath);
                ticks++;

                try { await Task.Delay(250, pumpDoneCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }, CancellationToken.None);

        try
        {
            _monitor.Event("INFO", "supervisor start", eventType: "supervisor_start");

            if (File.Exists(stopFlagPath))
            {
                stopFlagTriggered = true;
                _monitor.Event("INFO", "stop flag present at startup, exiting", eventType: "stop_requested");
                TryDeleteFile(stopFlagPath);
                _monitor.SetState("stopped");
                return Finish(ExitCodes.Ok, SupervisorOutcome.Stopped);
            }

            var links = ShareLinks.Load(_cfg.ResolveLinksFile());
            var files = links.Files.Select(f => new ShareFile(f.Id, f.Name, f.Size, f.Ancestors)).ToArray();
            _monitor.SetFileCounts(0, files.Length, 0, 0);

            var badLogins = new HashSet<string>(StringComparer.Ordinal);
            var syncedOnce = new HashSet<string>(StringComparer.Ordinal);
            bool sawAuthFailure = false;

            while (!stopCts.IsCancellationRequested)
            {
                // Reload pool each iteration so Chrome sync / token rotation changes are picked up.
                var pool = AccountPool.LoadFromDirectory(_accountsDir);
                string today = BeijingDate(_now());
                var acct = pool.Accounts
                    .Where(a => !pool.IsExhausted(a.UserId, today) && !badLogins.Contains(a.UserId))
                    .OrderBy(a => pool.ActiveUserId == a.UserId ? 0 : 1)
                    .FirstOrDefault();

                if (acct is null)
                {
                    if (sawAuthFailure || pool.Accounts.Count == 0)
                    {
                        // Give Chrome sync one last chance to provide a fresh/new account before exiting.
                        var synced = SafeChromeSync();
                        if (synced.Count > 0)
                        {
                            bool unlocked = false;
                            foreach (var uid in synced)
                            {
                                if (syncedOnce.Add(uid))
                                {
                                    badLogins.Remove(uid);
                                    unlocked = true;
                                }
                            }
                            if (unlocked) continue;
                        }

                        _monitor.SetState("waiting_login");
                        _monitor.Event("ERROR", "no valid account remaining; re-login required",
                            eventType: "auth_expired");
                        return Finish(ExitCodes.AuthExpired, SupervisorOutcome.AuthExpired);
                    }

                    if (_stopOnQuota)
                    {
                        _monitor.SetState("quota_exhausted");
                        _monitor.Event("WARN", "all accounts exhausted today; stopping due to --stop-on-quota",
                            eventType: "quota_exhausted");
                        return Finish(ExitCodes.QuotaExhausted, SupervisorOutcome.QuotaExhausted);
                    }

                    _monitor.SetState("waiting_quota");
                    LastOutcome = SupervisorOutcome.WaitingQuota;
                    _monitor.Event("WARN", "all accounts exhausted today; waiting for next day",
                        eventType: "quota_exhausted");
                    await WaitForNextDayAsync(stopCts.Token).ConfigureAwait(false);
                    continue;
                }

                string maskedAcct = AccountTokenStore.MaskUserId(acct.UserId);
                _monitor.SetAccountMasked(maskedAcct);
                _monitor.Event("INFO", $"using account {maskedAcct}");

                var client = _clientFactory(acct);
                try
                {
                    await client.EnsureLoginAsync(stopCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopCts.IsCancellationRequested)
                {
                    break;
                }
                catch (PikPakApiException ex)
                {
                    _monitor.SetLastErrorCode(ex.ErrorCode);
                    _monitor.Event("ERROR", $"login failed for {maskedAcct}: {ex.Message}",
                        eventType: ex.IsAuthError ? "auth_expired" : null, errorCode: ex.ErrorCode);
                    badLogins.Add(acct.UserId);
                    sawAuthFailure = true;
                    AllowFreshChromeRetry(SafeChromeSync(), badLogins, syncedOnce);
                    continue;
                }
                catch (Exception ex)
                {
                    _monitor.Event("ERROR", $"login failed for {maskedAcct}: {ex.Message}");
                    badLogins.Add(acct.UserId);
                    sawAuthFailure = true;
                    AllowFreshChromeRetry(SafeChromeSync(), badLogins, syncedOnce);
                    continue;
                }

                try
                {
                    var (limit, usage) = await client.GetQuotaAsync(stopCts.Token).ConfigureAwait(false);
                    _monitor.SetQuota(usage, limit);
                }
                catch (OperationCanceledException) when (stopCts.IsCancellationRequested)
                {
                    break;
                }
                catch (PikPakApiException ex) when (ex.IsAuthError)
                {
                    _monitor.SetLastErrorCode(ex.ErrorCode);
                    _monitor.Event("ERROR", $"auth expired fetching quota for {maskedAcct}: {ex.Message}",
                        eventType: "auth_expired", errorCode: ex.ErrorCode);
                    badLogins.Add(acct.UserId);
                    sawAuthFailure = true;
                    AllowFreshChromeRetry(SafeChromeSync(), badLogins, syncedOnce);
                    continue;
                }
                catch (Exception ex)
                {
                    _monitor.Event("WARN", $"quota query failed for {maskedAcct}: {ex.Message}");
                }

                var gateway = new PikPakGateway(client);
                var state = new PipelineState(_cfg.BaseDir, Path.GetFileName(_cfg.ResolveStateFile()));

                // Remove orphan restore copies from "Pack From Shared" to avoid hitting drive storage quota.
                try
                {
                    await CleanOrphanRestoreCopiesAsync(client, state, stopCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopCts.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _monitor.Event("WARN", "orphan restore cleanup failed: " + ex.Message);
                }

                var registry = _registryFactory();
                foreach (var lane in registry.EnabledLanes)
                    _monitor.RegisterLane(lane.Name);

                var progress = new Action<DownloadProgress>(p =>
                    _monitor.ReportProgress(p.BytesDone, p.TotalBytes, p.DoneBlocks, p.TotalBlocks));

                var renameMap = LoadRenameMap();
                var duplicateMap = LoadDuplicateMap();
                var pipeline = new FilePipeline(gateway, new MonitorFetcher(_fetcher, registry, _monitor, _clock), state,
                    _cfg.ResolveOutDir(), registry, maxLinkRefresh: 5, maxAttemptsPerBlock: _maxAttemptsPerBlock,
                    renameMap: renameMap, duplicates: duplicateMap, monitor: _monitor);
                pipeline.OnFileStart = f => _monitor.SetFile(f.Name, f.Size);
                pipeline.OnProgress = progress;

                int doneCount = 0;
                int skippedCount = 0;
                int failedCount = 0;
                _monitor.SetState("downloading");
                IReadOnlyList<FileResult> results;
                try
                {
                    results = await pipeline.RunAsync(files, stopCts.Token, links.ShareId, r =>
                    {
                        if (r.Outcome == FileOutcome.Done)
                        {
                            doneCount++;
                            _monitor.ClearFailedFile(r.File.Id);
                            _monitor.Event("INFO", $"{r.Outcome}: {r.File.Name}",
                                eventType: "file_done", fileId: r.File.Id);
                        }
                        else if (r.Outcome == FileOutcome.Skipped)
                        {
                            skippedCount++;
                            _monitor.ClearFailedFile(r.File.Id);
                            _monitor.Event("INFO", $"{r.Outcome}: {r.File.Name}",
                                eventType: "file_skipped", fileId: r.File.Id);
                        }
                        else if (r.Outcome == FileOutcome.AuthExpired)
                        {
                            _monitor.Event("ERROR", $"{r.Outcome}: {r.File.Name} — {r.Error}",
                                eventType: "auth_expired", fileId: r.File.Id, errorCode: r.ErrorCode);
                        }
                        else if (r.Outcome == FileOutcome.QuotaExhausted)
                        {
                            _monitor.Event("WARN", $"{r.Outcome}: {r.File.Name} — {r.Error}",
                                eventType: "quota_exhausted", fileId: r.File.Id, errorCode: r.ErrorCode);
                        }
                        else
                        {
                            failedCount++;
                            string evType = r.Error is not null &&
                                            r.Error.Contains("blocks failed after retries", StringComparison.OrdinalIgnoreCase)
                                ? "blocks_exhausted"
                                : "file_failed";
                            _monitor.RecordFailedFile(r.File.Id, r.File.Name, r.ErrorCode, r.Error);
                            _monitor.Event("ERROR", $"{r.Outcome}: {r.File.Name}" + (r.Error is null ? "" : " — " + r.Error),
                                eventType: evType, fileId: r.File.Id, errorCode: r.ErrorCode);
                        }

                        _monitor.SetFileCounts(doneCount + skippedCount, files.Length, failedCount, skippedCount);
                    }).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopCts.IsCancellationRequested)
                {
                    break;
                }

                if (stopCts.IsCancellationRequested) break;

                var authHit = results.Any(r => r.Outcome == FileOutcome.AuthExpired);
                if (authHit)
                {
                    badLogins.Add(acct.UserId);
                    sawAuthFailure = true;
                    AllowFreshChromeRetry(SafeChromeSync(), badLogins, syncedOnce);
                    _monitor.Event("ERROR", $"account {maskedAcct} auth expired, rotating",
                        eventType: "auth_expired");
                    continue;
                }

                var quotaHit = results.Any(r => r.Outcome == FileOutcome.QuotaExhausted);
                if (quotaHit)
                {
                    pool.MarkExhausted(acct.UserId, today);
                    pool.SaveStatus(Path.Combine(_accountsDir, "accounts_status.json"));
                    _monitor.Event("WARN", $"account {maskedAcct} quota exhausted, rotating",
                        eventType: "quota_exhausted");
                    continue;
                }

                if (results.All(r => r.Outcome is FileOutcome.Done or FileOutcome.Skipped))
                {
                    _monitor.SetState("done");
                    _monitor.Event("INFO", "all files done");
                    return Finish(ExitCodes.Ok, SupervisorOutcome.Completed);
                }

                LastOutcome = SupervisorOutcome.PartialFailure;
                _monitor.Event("WARN", "pipeline ended with failures; retrying in 20s");
                _monitor.SetState("retrying");
                try { await Task.Delay(20000, stopCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }

            if (stopFlagTriggered)
            {
                TryDeleteFile(stopFlagPath);
                _monitor.SetState("stopped");
                return Finish(ExitCodes.Ok, SupervisorOutcome.Stopped);
            }

            _monitor.SetState("stopped");
            return Finish(ExitCodes.Interrupted, SupervisorOutcome.Interrupted);
        }
        finally
        {
            pumpDoneCts.Cancel();
            try { await Task.WhenAny(pump, Task.Delay(500)).ConfigureAwait(false); } catch { }
            _monitor.Event("INFO", "supervisor stop", eventType: "supervisor_stop");
            WriteStatusAtomic(statusPath);
        }
    }

    private int Finish(int exitCode, SupervisorOutcome outcome)
    {
        LastExitCode = exitCode;
        LastOutcome = outcome;
        return exitCode;
    }

    private void WriteStatusAtomic(string statusPath)
    {
        try
        {
            AtomicFile.WriteJson(statusPath, _monitor.Snapshot(), new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = false,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
        }
        catch { }
    }

    private IReadOnlyList<string> SafeChromeSync()
    {
        try { return _chromeSync(_accountsDir) ?? Array.Empty<string>(); }
        catch { return Array.Empty<string>(); }
    }

    private static void AllowFreshChromeRetry(
        IReadOnlyList<string> synced, HashSet<string> badLogins, HashSet<string> syncedOnce)
    {
        foreach (var uid in synced)
        {
            if (syncedOnce.Add(uid))
                badLogins.Remove(uid);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>Load title-pipeline rename log if present.</summary>
    private RenameMap LoadRenameMap()
    {
        try
        {
            string configured = _cfg.Resolve(_cfg.TitlePipeline.RenameLogFile);
            if (File.Exists(configured)) return RenameMap.Load(configured);

            string outDir = Path.GetFullPath(_cfg.ResolveOutDir())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string root = Path.GetDirectoryName(outDir) ?? "";
            string legacyPath = Path.Combine(root, "tools", "title-pipeline", "state", "rename-log.json");
            return RenameMap.Load(legacyPath);
        }
        catch { return new RenameMap(); }
    }

    /// <summary>Load duplicate fileId mapping (duplicates.json).</summary>
    private DuplicateMap LoadDuplicateMap()
    {
        try { return DuplicateMap.Load(_cfg.ResolveDuplicatesFile()); }
        catch { return new DuplicateMap(); }
    }

    /// <summary>
    /// Remove orphan restore copies from "Pack From Shared" that are not referenced by any state entry.
    /// </summary>
    private async Task CleanOrphanRestoreCopiesAsync(PikPakClient client, PipelineState state, CancellationToken ct)
    {
        var roots = await client.ListDriveFilesAsync("", ct).ConfigureAwait(false);
        var sharedFolders = roots.Where(f => f.Kind == "drive#folder" &&
            string.Equals(f.Name, "Pack From Shared", StringComparison.OrdinalIgnoreCase)).ToList();
        if (sharedFolders.Count == 0) return;
        var referenced = new HashSet<string>(state.Files.Values
            .Select(v => v.OwnId).Where(x => !string.IsNullOrEmpty(x))!);
        foreach (var folder in sharedFolders)
        {
            var files = await client.ListDriveFilesAsync(folder.Id, ct).ConfigureAwait(false);
            var orphans = files.Where(f => f.Kind != "drive#folder" && !referenced.Contains(f.Id)).Select(f => f.Id).ToList();
            if (orphans.Count == 0) continue;
            await client.DeleteFilesAsync(orphans, ct).ConfigureAwait(false);
            _monitor.Event("INFO", $"cleaned {orphans.Count} orphan restore copies from {folder.Name}",
                eventType: "orphan_cleanup");
        }
    }

    private async Task WaitForNextDayAsync(CancellationToken ct)
    {
        var now = _now();
        var next = now.ToUniversalTime().AddHours(8).Date.AddDays(1).AddSeconds(5);
        var wait = next - now.ToUniversalTime().AddHours(8);
        if (wait < TimeSpan.FromSeconds(30)) wait = TimeSpan.FromSeconds(30);
        if (wait > TimeSpan.FromMinutes(5)) wait = TimeSpan.FromMinutes(5);
        try { await Task.Delay(wait, ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
    }

    /// <summary>Wraps a fetcher to record per-lane speed and cumulative downloaded bytes.</summary>
    private sealed class MonitorFetcher : IBlockFetcher
    {
        private readonly IBlockFetcher _inner;
        private readonly LaneRegistry _registry;
        private readonly DownloadMonitor _monitor;
        private readonly IClock _clock;

        public MonitorFetcher(IBlockFetcher inner, LaneRegistry registry, DownloadMonitor monitor, IClock clock)
        {
            _inner = inner;
            _registry = registry;
            _monitor = monitor;
            _clock = clock;
        }

        public async Task FetchAsync(string url, Lane lane, long start, long end,
            Action<ReadOnlyMemory<byte>> onChunk, CancellationToken ct)
        {
            await _inner.FetchAsync(url, lane, start, end, chunk =>
            {
                _monitor.AddLaneBytes(lane.Name, chunk.Length, _clock.Now);
                _monitor.AddAllTimeBytes(chunk.Length);
                onChunk(chunk);
            }, ct).ConfigureAwait(false);
        }

        public void Dispose() => _inner.Dispose();
    }
}
