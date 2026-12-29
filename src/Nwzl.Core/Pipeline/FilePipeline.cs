using Nwzl.Core.Download;
using Nwzl.Core.Lanes;
using Nwzl.Core.Monitor;
using Nwzl.Core.PikPak;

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
    private readonly IPikPakGateway _gateway;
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
    {
        _gateway = gateway;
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

    private async Task<FileResult> ProcessAsync(string shareId, ShareFile f, CancellationToken ct)
    {
        string dest = Path.Combine(_outDir, SafeName(f.Name));
        var rec = _state.GetOrAdd(f.Id, f.Name, f.Size);

        // 1. 已完成（同名文件存在且完整；残留的 dlstate 若显示块全满也算完成，清掉残留）
        if (IsCompletedOnDisk(dest, f.Size))
        {
            if (!string.IsNullOrEmpty(rec.OwnId))
            {
                await TryDeleteOwnAsync(rec.OwnId, ct).ConfigureAwait(false);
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
                    await TryDeleteOwnAsync(rec.OwnId, ct).ConfigureAwait(false);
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
                await TryDeleteOwnAsync(rec.OwnId, ct).ConfigureAwait(false);
                rec.OwnId = null;
            }
            TryDeleteFile(dest);
            TryDeleteFile(dest + ".dlstate.json");
            rec.Status = "done";
            _state.Save();
            return new FileResult(f, FileOutcome.Skipped);
        }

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
                    url = await _gateway.GetUrlAsync(ownId, f.Size, ct).ConfigureAwait(false);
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
                ownId = await _gateway.RestoreAsync(shareId, f.Id, f.Ancestors, ct).ConfigureAwait(false);
                rec.OwnId = ownId;
                _state.Save();
                url = await _gateway.GetUrlAsync(ownId, f.Size, ct).ConfigureAwait(false);
                if (url is null)
                    return Fail(f, "no web_content_link after restore");
            }

            // 3. Multi-block download with link refresh on LinkExpiredException.
            bool retriedMissingCopy = hadCachedOwnId && (clearedStaleOwnId || rec.OwnId != ownId);
            for (int attempt = 1; attempt <= _maxLinkRefresh; attempt++)
            {
                var state = DownloadState.Load(dest + ".dlstate.json", f.Size)
                            ?? DownloadState.Create(f.Size, TotalConns());
                using var target = new FileBlockTarget(dest, f.Size);
                var scheduler = new BlockScheduler(_fetcher, _registry, _clock, target, _maxAttemptsPerBlock, _monitor);
                using var saveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var saver = SaveLoopAsync(state, dest + ".dlstate.json", saveCts.Token);
                try
                {
                    await scheduler.RunAsync(url, state, ct, OnProgress).ConfigureAwait(false);
                    // Stop saver loop before removing .dlstate.json so it cannot rewrite the deleted file.
                    if (state.IsComplete && File.Exists(dest) && new FileInfo(dest).Length == f.Size)
                    {
                        saveCts.Cancel();
                        try { await saver.ConfigureAwait(false); } catch { }
                        TryDeleteFile(dest + ".dlstate.json");
                        rec.Status = "done";
                        rec.OwnId = null;
                        _state.Save();
                        await TryDeleteOwnAsync(ownId, ct).ConfigureAwait(false);
                        return new FileResult(f, FileOutcome.Done);
                    }
                    state.Save(dest + ".dlstate.json");
                }
                catch (LinkExpiredException)
                {
                    state.Save(dest + ".dlstate.json");
                    string? fresh = null;
                    try
                    {
                        fresh = await _gateway.GetUrlAsync(ownId, f.Size, ct).ConfigureAwait(false);
                    }
                    catch (PikPakApiException ex) when (ex.IsFileNotFound && !retriedMissingCopy)
                    {
                        retriedMissingCopy = true;
                        rec.OwnId = null;
                        _state.Save();
                        ownId = await _gateway.RestoreAsync(shareId, f.Id, f.Ancestors, ct).ConfigureAwait(false);
                        rec.OwnId = ownId;
                        _state.Save();
                        fresh = await _gateway.GetUrlAsync(ownId, f.Size, ct).ConfigureAwait(false);
                    }
                    if (fresh is null) return Fail(f, "own copy disappeared");
                    url = fresh;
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
