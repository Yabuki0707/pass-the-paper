using Nwzl.Core.Download;
using Nwzl.Core.Lanes;
using Nwzl.Core.Monitor;
using Nwzl.Core.PikPak;
using Nwzl.Core.Sources;

namespace Nwzl.Core.Pipeline;

/// <summary>FilePipeline 依赖的 PikPak 操作集合，便于测试替换。</summary>
public interface IPikPakGateway
{
    Task<string> RestoreAsync(string shareId, string shareFileId, string[] ancestors, CancellationToken ct);
    Task<string?> GetUrlAsync(string ownId, long sizeHint, CancellationToken ct);
    Task DeleteOwnAsync(string ownId, CancellationToken ct);
    Task<(long Limit, long Usage)> GetQuotaAsync(CancellationToken ct);
}

/// <summary>真实网关：包 PikPakClient，restore→ownId→web_content_link→删副本。</summary>
public sealed class PikPakGateway : IPikPakGateway
{
    private readonly PikPakClient _api;
    public PikPakGateway(PikPakClient api) => _api = api;

    public async Task<string> RestoreAsync(string shareId, string shareFileId, string[] ancestors, CancellationToken ct)
    {
        var trace = await _api.RestoreAsync(shareId, new[] { shareFileId }, ancestors, "", ct).ConfigureAwait(false);
        if (trace.TryGetValue(shareFileId, out var ownId) && !string.IsNullOrEmpty(ownId)) return ownId;
        foreach (var kv in trace)
            if (kv.Value == shareFileId) return kv.Key;
        throw new PikPakApiException(-1, "restore returned no ownId for " + shareFileId);
    }

    public async Task<string?> GetUrlAsync(string ownId, long sizeHint, CancellationToken ct)
    {
        for (int i = 0; i < 4; i++)
        {
            try
            {
                var f = await _api.GetOwnFileAsync(ownId, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(f.WebContentLink)) return f.WebContentLink;
            }
            catch (PikPakApiException ex) when (ex.IsFileNotFound) { throw; } // Let FilePipeline clear stale ownId and re-restore once.
            catch (PikPakApiException) { throw; }
            catch { }
            await Task.Delay(1500, ct).ConfigureAwait(false);
        }
        return null;
    }

    public Task DeleteOwnAsync(string ownId, CancellationToken ct)
        => _api.DeleteFilesAsync(new[] { ownId }, ct);

    public Task<(long Limit, long Usage)> GetQuotaAsync(CancellationToken ct)
        => _api.GetQuotaAsync(ct);
}

/// <summary>
/// 逐文件流水线：已完成直接跳过；否则 restore（或复用 ownId）→ 取直链 → 分片下载 → 删自己的副本。
/// 链接过期（LinkExpiredException）时刷新直链重试，最多 5 次。
/// </summary>
public sealed class FilePipeline
{
    private readonly IPikPakGateway? _gateway;
    private readonly IBlockFetcher _fetcher;
    private readonly PipelineState _state;
    private readonly string _outDir;
    private readonly LaneRegistry _registry;
    private readonly Nwzl.Core.Common.IClock _clock;
    private readonly int _maxLinkRefresh;
    private readonly int _maxAttemptsPerBlock;
    private readonly RenameMap? _renameMap;
    private readonly DuplicateMap? _duplicates;
    private readonly DownloadMonitor? _monitor;

    /// <summary>开始处理某个文件（含跳过的）：参数是 ShareFile。用于监控当前文件。</summary>
    public Action<ShareFile>? OnFileStart { get; set; }

    /// <summary>下载进度回调（字节数、块数、速度），用于监控。</summary>
    public Action<DownloadProgress>? OnProgress { get; set; }

    public FilePipeline(IPikPakGateway gateway, IBlockFetcher fetcher, PipelineState state, string outDir,
        LaneRegistry? registry = null, Nwzl.Core.Common.IClock? clock = null,
        int maxLinkRefresh = 5, int maxAttemptsPerBlock = 4, RenameMap? renameMap = null,
        DuplicateMap? duplicates = null, DownloadMonitor? monitor = null)
        : this(fetcher, state, outDir, registry, clock, maxLinkRefresh, maxAttemptsPerBlock, renameMap, duplicates, monitor)
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
    }

    public FilePipeline(IBlockFetcher fetcher, PipelineState state, string outDir,
        LaneRegistry? registry = null, Nwzl.Core.Common.IClock? clock = null,
        int maxLinkRefresh = 5, int maxAttemptsPerBlock = 4, RenameMap? renameMap = null,
        DuplicateMap? duplicates = null, DownloadMonitor? monitor = null)
    {
        _fetcher = fetcher;
        _state = state;
        _outDir = outDir;
        _registry = registry ?? new LaneRegistry();
        _clock = clock ?? new Nwzl.Core.Common.SystemClock();
        _maxLinkRefresh = maxLinkRefresh;
        _maxAttemptsPerBlock = maxAttemptsPerBlock;
        _renameMap = renameMap;
        _duplicates = duplicates;
        _monitor = monitor;
    }

    public async Task<IReadOnlyList<FileResult>> RunAsync(IReadOnlyList<ShareFile> files,
        CancellationToken ct, string shareId = "", Action<FileResult>? onResult = null)
    {
        Directory.CreateDirectory(_outDir);
        var results = new List<FileResult>();
        foreach (var f in files)
        {
            if (ct.IsCancellationRequested) break;
            OnFileStart?.Invoke(f);
            var r = await ProcessAsync(shareId, f, ct).ConfigureAwait(false);
            results.Add(r);
            onResult?.Invoke(r);
            if (r.Outcome is FileOutcome.QuotaExhausted or FileOutcome.AuthExpired) break;
        }
        return results;
    }

    /// <summary>
    /// Downloads items resolved through an <see cref="IDownloadSource"/> using the same multi-lane
    /// <see cref="BlockScheduler"/>, <see cref="DownloadState"/>, <see cref="LaneRegistry"/>,
    /// <see cref="DownloadMonitor"/>, rename/duplicate skip checks, and link-refresh loop.
    /// Supports per-request <see cref="ResolvedDownload.Headers"/> and single-stream fallback when
    /// <see cref="ResolvedDownload.SupportsRange"/> is <see langword="false"/> (including unknown size).
    /// </summary>
    public async Task<IReadOnlyList<FileResult>> RunAsync(
        IDownloadSource source,
        IReadOnlyList<SourceItem> items,
        CancellationToken ct,
        Action<FileResult>? onResult = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(items);
        Directory.CreateDirectory(_outDir);
        var results = new List<FileResult>();
        foreach (var item in items)
        {
            if (ct.IsCancellationRequested) break;
            var r = await ProcessSourceItemAsync(source, item, ct).ConfigureAwait(false);
            results.Add(r);
            onResult?.Invoke(r);
            if (r.Outcome is FileOutcome.QuotaExhausted or FileOutcome.AuthExpired) break;
        }
        return results;
    }

    /// <summary>Processes a single <see cref="SourceItem"/> through <paramref name="source"/> and the block downloader.</summary>
    public async Task<FileResult> ProcessSourceItemAsync(IDownloadSource source, SourceItem item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(item);
        Directory.CreateDirectory(_outDir);

        string[] ancestors = item.Ancestors ?? Array.Empty<string>();
        var provisional = new ShareFile(item.Id, item.Name, item.Size, ancestors);
        var rec = _state.GetOrAdd(item.Id, item.Name, item.Size);

        // Pre-resolve skip checks when filename and size are already known.
        if (item.Size > 0 && !string.IsNullOrWhiteSpace(item.Name))
        {
            OnFileStart?.Invoke(provisional);
            string preDest = Path.Combine(_outDir, SafeName(item.Name));
            var skipped = await TrySkipBeforeDownloadAsync(provisional, rec, preDest, TryDeleteOwnAsync, ct).ConfigureAwait(false);
            if (skipped is not null) return skipped;
        }

        SourceItem effectiveItem = item;
        if (!string.IsNullOrEmpty(rec.OwnId) &&
            (item.Metadata is null || !item.Metadata.Keys.Any(k => string.Equals(k, "ownId", StringComparison.OrdinalIgnoreCase))))
        {
            var meta = item.Metadata is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(item.Metadata, StringComparer.OrdinalIgnoreCase);
            meta["ownId"] = rec.OwnId;
            effectiveItem = item with { Metadata = meta };
        }

        try
        {
            var current = await source.ResolveAsync(effectiveItem, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(current.Url))
            {
                await TryReleaseSourceAsync(source, effectiveItem, current, ct).ConfigureAwait(false);
                return Fail(provisional, "source returned empty download URL");
            }

            string fileName = !string.IsNullOrWhiteSpace(current.FileName)
                ? current.FileName
                : (!string.IsNullOrWhiteSpace(item.Name) ? item.Name : "download");
            long size = current.Size > 0 ? current.Size : item.Size;
            var file = new ShareFile(item.Id, fileName, size, ancestors);

            if (string.IsNullOrEmpty(rec.Name) || rec.Size == 0)
            {
                rec.Name = fileName;
                if (size > 0) rec.Size = size;
            }
            if (item.Size <= 0 || string.IsNullOrWhiteSpace(item.Name))
                OnFileStart?.Invoke(file);

            string dest = Path.Combine(_outDir, SafeName(fileName));
            if (size > 0 && (item.Size <= 0 || string.IsNullOrWhiteSpace(item.Name) || !string.Equals(fileName, item.Name, StringComparison.Ordinal)))
            {
                var skipped = await TrySkipBeforeDownloadAsync(file, rec, dest, async (oldOwnId, token) =>
                {
                    await TryDeleteOwnAsync(oldOwnId, token).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
                if (skipped is not null)
                {
                    await TryReleaseSourceAsync(source, effectiveItem, current, ct).ConfigureAwait(false);
                    return skipped;
                }
            }

            if (size <= 0 && current.SupportsRange)
            {
                await TryReleaseSourceAsync(source, effectiveItem, current, ct).ConfigureAwait(false);
                return Fail(file, "resolved download size is unknown");
            }

            if (!string.IsNullOrEmpty(current.Handle))
            {
                rec.OwnId = current.Handle;
                _state.Save();
            }

            return await DownloadWithRefreshAsync(
                file,
                rec,
                dest,
                current.Url,
                current.Headers,
                current.SupportsRange,
                async token =>
                {
                    ResolvedDownload? refreshed;
                    try
                    {
                        refreshed = await source.RefreshAsync(effectiveItem, current, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        return (null, null, current.SupportsRange, ex.Message);
                    }

                    if (refreshed is null || string.IsNullOrWhiteSpace(refreshed.Url))
                        return (null, null, current.SupportsRange, "link refresh unavailable");

                    current = refreshed;
                    if (!string.IsNullOrEmpty(refreshed.Handle))
                    {
                        rec.OwnId = refreshed.Handle;
                        _state.Save();
                    }
                    return (refreshed.Url, refreshed.Headers, refreshed.SupportsRange, null);
                },
                token => TryReleaseSourceAsync(source, effectiveItem, current, token),
                ct).ConfigureAwait(false);
        }
        catch (PikPakApiException ex) when (ex.IsAuthError)
        {
            _state.Save();
            return new FileResult(provisional, FileOutcome.AuthExpired, ex.Message, ex.ErrorCode);
        }
        catch (PikPakApiException ex) when (ex.IsQuotaExceeded)
        {
            _state.Save();
            return new FileResult(provisional, FileOutcome.QuotaExhausted, ex.Message, ex.ErrorCode);
        }
        catch (PikPakApiException ex)
        {
            _state.Save();
            return Fail(provisional, ex.Message, ex.ErrorCode);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _state.Save();
            return Fail(provisional, ex.Message);
        }
    }

    private async Task<FileResult> ProcessAsync(string shareId, ShareFile f, CancellationToken ct)
    {
        var gateway = _gateway ?? throw new InvalidOperationException("PikPak gateway is not configured for ShareFile runs.");
        string dest = Path.Combine(_outDir, SafeName(f.Name));
        var rec = _state.GetOrAdd(f.Id, f.Name, f.Size);

        var skipped = await TrySkipBeforeDownloadAsync(f, rec, dest, TryDeleteOwnAsync, ct).ConfigureAwait(false);
        if (skipped is not null) return skipped;

        try
        {
            // 2. Obtain ownId: reuse cached record or restore from share.
            string ownId = rec.OwnId ?? "";
            string? url = null;
            bool hadCachedOwnId = ownId.Length > 0;
            bool clearedStaleOwnId = false;
            if (hadCachedOwnId)
            {
                try
                {
                    url = await gateway.GetUrlAsync(ownId, f.Size, ct).ConfigureAwait(false);
                }
                catch (PikPakApiException ex) when (ex.IsFileNotFound)
                {
                    // Stale/deleted restore copy (error 5 file_not_found): clear ownId and restore once.
                    rec.OwnId = null;
                    _state.Save();
                    ownId = "";
                    clearedStaleOwnId = true;
                    url = null;
                }
            }
            if (url is null)
            {
                if (ownId.Length > 0 && !clearedStaleOwnId)
                {
                    await TryDeleteOwnAsync(ownId, ct).ConfigureAwait(false);
                    rec.OwnId = null;
                    _state.Save();
                }
                ownId = await gateway.RestoreAsync(shareId, f.Id, f.Ancestors, ct).ConfigureAwait(false);
                rec.OwnId = ownId;
                _state.Save();
                url = await gateway.GetUrlAsync(ownId, f.Size, ct).ConfigureAwait(false);
                if (url is null)
                    return Fail(f, "no web_content_link after restore");
            }

            // 3. Multi-block download with link refresh on LinkExpiredException.
            bool retriedMissingCopy = hadCachedOwnId && (clearedStaleOwnId || rec.OwnId != ownId);
            return await DownloadWithRefreshAsync(
                f,
                rec,
                dest,
                url,
                headers: null,
                supportsRange: true,
                async token =>
                {
                    string? fresh;
                    try
                    {
                        fresh = await gateway.GetUrlAsync(ownId, f.Size, token).ConfigureAwait(false);
                    }
                    catch (PikPakApiException ex) when (ex.IsFileNotFound && !retriedMissingCopy)
                    {
                        retriedMissingCopy = true;
                        rec.OwnId = null;
                        _state.Save();
                        ownId = await gateway.RestoreAsync(shareId, f.Id, f.Ancestors, token).ConfigureAwait(false);
                        rec.OwnId = ownId;
                        _state.Save();
                        fresh = await gateway.GetUrlAsync(ownId, f.Size, token).ConfigureAwait(false);
                    }
                    return fresh is null ? (null, null, true, "own copy disappeared") : (fresh, null, true, null);
                },
                token => TryDeleteOwnAsync(ownId, token),
                ct).ConfigureAwait(false);
        }
        catch (PikPakApiException ex) when (ex.IsAuthError)
        {
            _state.Save();
            return new FileResult(f, FileOutcome.AuthExpired, ex.Message, ex.ErrorCode);
        }
        catch (PikPakApiException ex) when (ex.IsQuotaExceeded)
        {
            _state.Save();
            return new FileResult(f, FileOutcome.QuotaExhausted, ex.Message, ex.ErrorCode);
        }
        catch (PikPakApiException ex)
        {
            _state.Save();
            return Fail(f, ex.Message, ex.ErrorCode);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keep single-file failures isolated so the rest of the queue can continue.
            _state.Save();
            return Fail(f, ex.Message);
        }
    }

    private async Task<FileResult?> TrySkipBeforeDownloadAsync(
        ShareFile f,
        FileRecord rec,
        string dest,
        Func<string, CancellationToken, Task> releaseOwnId,
        CancellationToken ct)
    {
        // 1. 已完成（同名文件存在且完整；残留的 dlstate 若显示块全满也算完成，清掉残留）
        if (IsCompletedOnDisk(dest, f.Size))
        {
            if (!string.IsNullOrEmpty(rec.OwnId))
            {
                await releaseOwnId(rec.OwnId, ct).ConfigureAwait(false);
                rec.OwnId = null;
            }
            rec.Status = "done";
            _state.Save();
            return new FileResult(f, FileOutcome.Skipped);
        }

        // 1b. 被标题流水线改过名：rename-log 里有 old→new，且新名的文件已在磁盘上
        var renamed = _renameMap?.Resolve(Path.GetFileName(_outDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), f.Name);
        if (renamed is not null)
        {
            string renamedPath = Path.Combine(_outDir, SafeName(renamed));
            if (IsCompletedOnDisk(renamedPath, f.Size))
            {
                if (!string.IsNullOrEmpty(rec.OwnId))
                {
                    await releaseOwnId(rec.OwnId, ct).ConfigureAwait(false);
                    rec.OwnId = null;
                }
                rec.Status = "done";
                _state.Save();
                return new FileResult(f, FileOutcome.Skipped);
            }
        }

        // 1c. 分享内重复文件：同一内容在分享里有多个 fileId（服务端 hash 相同 + 整文件 SHA-1 验证）。
        // 主 fileId 已完成时直接跳过，并清掉本项的残件（半成品/断点/restore 副本），不浪费流量和时间。
        if (_duplicates is not null && _duplicates.TryGetPrimary(f.Id, out var primaryId)
            && _state.Files.TryGetValue(primaryId, out var primaryRec) && primaryRec.Status == "done")
        {
            if (!string.IsNullOrEmpty(rec.OwnId))
            {
                await releaseOwnId(rec.OwnId, ct).ConfigureAwait(false);
                rec.OwnId = null;
            }
            TryDeleteFile(dest);
            TryDeleteFile(dest + ".dlstate.json");
            rec.Status = "done";
            _state.Save();
            return new FileResult(f, FileOutcome.Skipped);
        }

        return null;
    }

    private async Task<FileResult> DownloadWithRefreshAsync(
        ShareFile f,
        FileRecord rec,
        string dest,
        string url,
        IReadOnlyDictionary<string, string>? headers,
        bool supportsRange,
        Func<CancellationToken, Task<(string? Url, IReadOnlyDictionary<string, string>? Headers, bool SupportsRange, string? Error)>> refreshUrl,
        Func<CancellationToken, Task> onCompleted,
        CancellationToken ct)
    {
        for (int attempt = 1; attempt <= _maxLinkRefresh; attempt++)
        {
            if (!supportsRange)
            {
                return await DownloadSingleStreamWithRefreshAsync(
                    f, rec, dest, url, headers, refreshUrl, onCompleted, ct,
                    remainingRefreshes: _maxLinkRefresh - attempt + 1).ConfigureAwait(false);
            }

            if (f.Size <= 0)
                return Fail(f, "resolved download size is unknown");

            var state = DownloadState.Load(dest + ".dlstate.json", f.Size)
                        ?? DownloadState.Create(f.Size, TotalConns());
            using var target = new FileBlockTarget(dest, f.Size);
            var scheduler = new BlockScheduler(_fetcher, _registry, _clock, target, _maxAttemptsPerBlock, _monitor);
            using var saveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var saver = SaveLoopAsync(state, dest + ".dlstate.json", saveCts.Token);
            try
            {
                await scheduler.RunAsync(url, state, headers, ct, OnProgress).ConfigureAwait(false);
                // Stop saver loop before removing .dlstate.json so it cannot rewrite the deleted file.
                if (state.IsComplete && File.Exists(dest) && new FileInfo(dest).Length == f.Size)
                {
                    saveCts.Cancel();
                    try { await saver.ConfigureAwait(false); } catch { }
                    TryDeleteFile(dest + ".dlstate.json");
                    rec.Status = "done";
                    rec.OwnId = null;
                    _state.Save();
                    await onCompleted(ct).ConfigureAwait(false);
                    return new FileResult(f, FileOutcome.Done);
                }
                state.Save(dest + ".dlstate.json");
            }
            catch (LinkExpiredException)
            {
                state.Save(dest + ".dlstate.json");
                var (fresh, freshHeaders, freshSupportsRange, failError) = await refreshUrl(ct).ConfigureAwait(false);
                if (fresh is null) return Fail(f, failError ?? "own copy disappeared");
                url = fresh;
                headers = freshHeaders;
                supportsRange = freshSupportsRange;
                await Task.Delay(1000, ct).ConfigureAwait(false);
                continue;
            }
            catch (BlocksFailedException bfex)
            {
                state.Save(dest + ".dlstate.json");
                return Fail(f, bfex.Message);
            }
            finally
            {
                saveCts.Cancel();
                try { await saver.ConfigureAwait(false); } catch { }
            }
        }
        return Fail(f, "link refresh attempts exhausted");
    }

    private async Task<FileResult> DownloadSingleStreamWithRefreshAsync(
        ShareFile f,
        FileRecord rec,
        string dest,
        string url,
        IReadOnlyDictionary<string, string>? headers,
        Func<CancellationToken, Task<(string? Url, IReadOnlyDictionary<string, string>? Headers, bool SupportsRange, string? Error)>> refreshUrl,
        Func<CancellationToken, Task> onCompleted,
        CancellationToken ct,
        int remainingRefreshes)
    {
        var primaryLanes = _registry.Groups
            .Select(g => g.Primary)
            .Where(l => l.Config.Enabled)
            .ToArray();
        if (primaryLanes.Length == 0)
            return Fail(f, "no enabled download lanes available");

        void SyncLaneStatus(Lane lane)
            => _monitor?.SetLaneState(lane.Name, lane.Health.StatusAt(_clock.Now), lane.Health.DispatchWeight);

        string tempPath = dest + ".nwzl_stream.tmp";
        long expectedSize = f.Size;
        int laneCursor = 0;
        int maxLaneAttempts = Math.Max(1, Math.Max(primaryLanes.Length, _maxAttemptsPerBlock));
        string lastError = "single-stream download failed";

        try
        {
            for (int refresh = 1; refresh <= Math.Max(1, remainingRefreshes); refresh++)
            {
                bool linkExpired = false;
                for (int attempt = 1; attempt <= maxLaneAttempts; attempt++)
                {
                    ct.ThrowIfCancellationRequested();

                    var now = _clock.Now;
                    Lane? lane = null;
                    for (int offset = 0; offset < primaryLanes.Length; offset++)
                    {
                        int idx = (laneCursor + offset) % primaryLanes.Length;
                        if (primaryLanes[idx].Health.IsUsable(now))
                        {
                            lane = primaryLanes[idx];
                            laneCursor = (idx + 1) % primaryLanes.Length;
                            break;
                        }
                        SyncLaneStatus(primaryLanes[idx]);
                    }
                    if (lane is null)
                        return Fail(f, lastError);

                    TryDeleteFile(tempPath);
                    long received = 0;
                    var speed = new SpeedMeter();
                    var t0 = _clock.Now;

                    try
                    {
                        await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072))
                        {
                            await _fetcher.FetchStreamAsync(url, lane, headers, chunk =>
                            {
                                fs.Write(chunk.Span);
                                received += chunk.Length;
                                speed.Add(chunk.Length, _clock.Now);
                                OnProgress?.Invoke(new DownloadProgress(
                                    received,
                                    expectedSize > 0 ? expectedSize : received,
                                    0,
                                    1,
                                    speed.RateAt(_clock.Now)));
                            }, ct).ConfigureAwait(false);
                            await fs.FlushAsync(ct).ConfigureAwait(false);
                        }

                        if (expectedSize > 0 && received != expectedSize)
                            throw new FetchException(FetchErrorKind.Transient,
                                $"stream size mismatch: received {received}/{expectedSize}");

                        double secs = Math.Max(0.001, (_clock.Now - t0).TotalSeconds);
                        lane.Health.RecordSuccess(_clock.Now, _clock.Now - t0, received / secs);
                        SyncLaneStatus(lane);

                        File.Move(tempPath, dest, overwrite: true);
                        TryDeleteFile(dest + ".dlstate.json");
                        if (rec.Size <= 0 && received > 0) rec.Size = received;
                        rec.Status = "done";
                        rec.OwnId = null;
                        _state.Save();
                        await onCompleted(ct).ConfigureAwait(false);
                        OnProgress?.Invoke(new DownloadProgress(
                            received,
                            expectedSize > 0 ? expectedSize : received,
                            1,
                            1,
                            speed.RateAt(_clock.Now)));
                        return new FileResult(f, FileOutcome.Done);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (FetchException fex)
                    {
                        TryDeleteFile(tempPath);
                        lane.Health.RecordFailure(_clock.Now);
                        lane.Health.NoteErrorKind(fex.Kind.ToString());
                        lastError = fex.Message;
                        if (fex.Kind == FetchErrorKind.LinkExpired)
                        {
                            SyncLaneStatus(lane);
                            linkExpired = true;
                            break;
                        }
                        if (fex.Kind == FetchErrorKind.Throttled)
                            lane.Health.ForceCooldown(_clock.Now);
                        SyncLaneStatus(lane);
                        if (fex.Kind == FetchErrorKind.Fatal)
                            return Fail(f, fex.Message);
                    }
                    catch (Exception ex)
                    {
                        TryDeleteFile(tempPath);
                        lane.Health.RecordFailure(_clock.Now);
                        SyncLaneStatus(lane);
                        lastError = ex.Message;
                    }
                }

                if (!linkExpired)
                    return Fail(f, lastError);

                var (fresh, freshHeaders, _, failError) = await refreshUrl(ct).ConfigureAwait(false);
                if (fresh is null)
                    return Fail(f, failError ?? "link refresh unavailable");
                url = fresh;
                headers = freshHeaders;
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }

            return Fail(f, "link refresh attempts exhausted");
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static async Task TryReleaseSourceAsync(
        IDownloadSource source, SourceItem item, ResolvedDownload resolved, CancellationToken ct)
    {
        try { await source.ReleaseAsync(item, resolved, ct).ConfigureAwait(false); }
        catch { }
    }

    private static async Task SaveLoopAsync(DownloadState state, string path, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(2000, ct).ConfigureAwait(false);
                state.Save(path);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task TryDeleteOwnAsync(string ownId, CancellationToken ct)
    {
        if (_gateway is null) return;
        try { await _gateway.DeleteOwnAsync(ownId, ct).ConfigureAwait(false); }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); } catch { }
    }

    /// <summary>
    /// 磁盘上是否已完成：文件存在且大小匹配，且没有 dlstate 或 dlstate 显示全部块已完成。
    /// 旧的保存循环竞态会在完成后残留一个「块全满」的 dlstate，若不认它会重跑 restore 并报 restore task error。
    /// </summary>
    private static bool IsCompletedOnDisk(string path, long expectedSize)
    {
        if (!File.Exists(path)) return false;
        if (new FileInfo(path).Length != expectedSize) return false;
        string dlstate = path + ".dlstate.json";
        if (!File.Exists(dlstate)) return true;
        try
        {
            var st = DownloadState.Load(dlstate, expectedSize);
            if (st is not null && st.IsComplete)
            {
                TryDeleteFile(dlstate);
                return true;
            }
        }
        catch { }
        return false;
    }

    private int TotalConns()
        => Math.Max(1, _registry.Groups.Sum(g => Math.Max(1, g.Primary.Config.Conns)));

    private static FileResult Fail(ShareFile f, string error, int? errorCode = null)
        => new(f, FileOutcome.Failed, error, errorCode);

    public static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) || c == '/' || c == '\\' ? '_' : c).ToArray();
        var s = new string(chars).Trim().TrimEnd('.');
        return s.Length == 0 ? "unnamed" : s;
    }
}
