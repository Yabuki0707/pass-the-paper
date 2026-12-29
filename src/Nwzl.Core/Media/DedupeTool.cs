using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nwzl.Core.Common;
using Nwzl.Core.Config;

namespace Nwzl.Core.Media;

/// <summary>Scanned video candidate evaluated for duplicate grouping and keeper selection.</summary>
public sealed record DedupeFileInfo(
    string FullPath,
    string RelativePath,
    string FileName,
    long Size,
    long MtimeUnix,
    int Width,
    int Height,
    string ContentKey,
    string Sha256);

/// <summary>Exact-fingerprint duplicate group with deterministically selected keeper.</summary>
public sealed record DedupeGroup(
    string ContentKey,
    string Sha256,
    long Size,
    DedupeFileInfo Keeper,
    IReadOnlyList<DedupeFileInfo> Duplicates,
    long ReclaimableBytes);

/// <summary>Single undoable original-to-trash move entry recorded in <c>dedupe-log.json</c>.</summary>
public sealed record DedupeMoveEntry(
    string OriginalPath,
    string OriginalRelativePath,
    string TrashPath,
    string ContentKey,
    string Sha256,
    long Size,
    string KeeperRelativePath,
    string MovedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RestoredAt = null);

/// <summary>Execution options for <see cref="DedupeTool.RestoreAsync"/>.</summary>
public sealed class DedupeRestoreOptions
{
    public string LibraryRoot { get; set; } = "";
    public string? LogFile { get; set; }
    public string? Batch { get; set; }
    public bool All { get; set; } = false;
    public bool DryRun { get; set; } = true;
    public bool Apply { get; set; } = false;

    public static DedupeRestoreOptions FromConfig(NwzlConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        return new DedupeRestoreOptions
        {
            LibraryRoot = cfg.ResolveLibraryRoot(),
        };
    }
}

/// <summary>Per-entry outcome returned by <see cref="DedupeTool.RestoreAsync"/>.</summary>
public sealed record DedupeRestoreEntryResult(
    string OriginalPath,
    string TrashPath,
    string Status,
    string Batch,
    long Size,
    string? Error = null);

/// <summary>Structured summary returned by <see cref="DedupeTool.RestoreAsync"/>.</summary>
public sealed class DedupeRestoreResult
{
    public bool DryRun { get; init; }
    public int BatchesProcessed { get; init; }
    public int TotalCandidates { get; init; }
    public int RestoredCount { get; init; }
    public long RestoredBytes { get; init; }
    public int SkippedCount { get; init; }
    public int FailedCount { get; init; }
    public IReadOnlyList<string> LogPaths { get; init; } = Array.Empty<string>();
    public IReadOnlyList<DedupeRestoreEntryResult> Items { get; init; } = Array.Empty<DedupeRestoreEntryResult>();
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

/// <summary>On-disk undo manifest written atomically when moving duplicate files to trash.</summary>
public sealed class DedupeLogDocument
{
    public int Version { get; set; } = 1;
    public string CreatedAt { get; set; } = "";
    public string LibraryRoot { get; set; } = "";
    public string TrashDir { get; set; } = "";
    public List<DedupeMoveEntry> Moves { get; set; } = new();
}

/// <summary>Execution options for <see cref="DedupeTool"/>.</summary>
public sealed class DedupeOptions
{
    public string LibraryRoot { get; set; } = "";
    public string? TrashDir { get; set; }
    public string? LogFile { get; set; }
    public string? FfmpegDir { get; set; }
    public bool DryRun { get; set; } = true;
    public bool MoveToTrash { get; set; } = false;
    public bool VerifyFullSha256 { get; set; } = true;
    public bool ProbeDimensions { get; set; } = false;
    public List<string> SkipDirs { get; set; } = new() { "assets", "data", "tools", "state", "web" };
    public List<string> AllowedExtensions { get; set; } = new()
    {
        ".mp4", ".m4v", ".webm", ".mkv", ".mov", ".avi", ".flv", ".ts", ".wmv", ".mpg", ".mpeg", ".3gp",
    };

    /// <summary>Optional resolution lookup hook used when selecting the best keeper in a duplicate group.</summary>
    public Func<string, CancellationToken, Task<(int Width, int Height)>>? DimensionProvider { get; set; }

    /// <summary>Optional clock hook for deterministic trash directory timestamps in unit tests.</summary>
    public Func<DateTimeOffset>? Clock { get; set; }

    public static DedupeOptions FromConfig(NwzlConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        return new DedupeOptions
        {
            LibraryRoot = cfg.ResolveLibraryRoot(),
            FfmpegDir = string.IsNullOrWhiteSpace(cfg.FfmpegDir) ? null : cfg.Resolve(cfg.FfmpegDir),
            SkipDirs = new List<string>(cfg.Manifest.SkipDirs),
            AllowedExtensions = new List<string>(cfg.Server.AllowedExtensions),
        };
    }
}

/// <summary>Structured summary returned by <see cref="DedupeTool.RunAsync"/>.</summary>
public sealed class DedupeResult
{
    public int Scanned { get; init; }
    public int GroupCount { get; init; }
    public int DuplicateFileCount { get; init; }
    public long ReclaimableBytes { get; init; }
    public bool DryRun { get; init; }
    public int MovedCount { get; init; }
    public long MovedBytes { get; init; }
    public string? TrashDir { get; init; }
    public string? LogPath { get; init; }
    public IReadOnlyList<DedupeGroup> Groups { get; init; } = Array.Empty<DedupeGroup>();
    public IReadOnlyList<DedupeMoveEntry> Moves { get; init; } = Array.Empty<DedupeMoveEntry>();
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Scans a video library for exact byte-fingerprint duplicates using <see cref="ContentFingerprint"/>.
/// Defaults to <see cref="DedupeOptions.DryRun"/> = <c>true</c>. When moving duplicates, relocates them
/// into a reversible trash directory preserving relative folder structure and writes atomic <c>dedupe-log.json</c>.
/// Never deletes user videos.
/// </summary>
public static class DedupeTool
{
    private static readonly string[] DuplicateMarkers =
    {
        "(dup)", "（dup）", "_dup", "-dup",
        "(重复)", "（重复）", "(副本)", "（副本）",
        " - copy",
    };

    public static async Task<DedupeResult> RunAsync(
        DedupeOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.LibraryRoot))
            throw new ArgumentException("LibraryRoot is required.", nameof(options));

        string rootFull = Path.GetFullPath(options.LibraryRoot);
        string? explicitTrashNorm = !string.IsNullOrWhiteSpace(options.TrashDir)
            ? Path.GetFullPath(options.TrashDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : null;

        var errors = new List<string>();
        var scanned = ScanVideos(rootFull, explicitTrashNorm, options, errors);

        // Pre-group by (Size, ContentKey) so full SHA-256 is only computed for real collision candidates.
        var candidateBuckets = scanned
            .GroupBy(x => (x.Size, x.ContentKey))
            .Where(g => g.Count() >= 2)
            .ToList();

        string? ffprobePath = options.DimensionProvider is null && options.ProbeDimensions
            ? FfmpegLocator.FindTool("ffprobe", options.FfmpegDir)
            : null;

        var verifiedBuckets = new Dictionary<(long Size, string Fingerprint), List<DedupeFileInfo>>();
        foreach (var bucket in candidateBuckets)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var item in bucket)
            {
                ct.ThrowIfCancellationRequested();
                string fingerprint;
                if (options.VerifyFullSha256)
                {
                    try
                    {
                        fingerprint = await ContentFingerprint.ComputeFullSha256Async(item.FullPath, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"SHA-256 failed ({item.RelativePath}): {ex.Message}");
                        continue;
                    }
                }
                else
                {
                    fingerprint = item.ContentKey;
                }

                var key = (item.Size, fingerprint);
                if (!verifiedBuckets.TryGetValue(key, out var list))
                {
                    list = new List<DedupeFileInfo>();
                    verifiedBuckets[key] = list;
                }
                list.Add(item with { Sha256 = fingerprint });
            }
        }

        var groups = new List<DedupeGroup>();
        long totalReclaimable = 0;
        int totalDupCount = 0;

        foreach (var entry in verifiedBuckets.Values.Where(l => l.Count >= 2))
        {
            ct.ThrowIfCancellationRequested();

            // Optionally enrich dimensions only for confirmed duplicate groups.
            var enriched = new List<DedupeFileInfo>(entry.Count);
            foreach (var f in entry)
            {
                int w = f.Width;
                int h = f.Height;
                if (options.DimensionProvider is not null)
                {
                    try { (w, h) = await options.DimensionProvider(f.FullPath, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch { /* Keep (0,0) on probe failure. */ }
                }
                else if (options.ProbeDimensions && !string.IsNullOrEmpty(ffprobePath))
                {
                    (w, h) = await ProbeDimensionsAsync(ffprobePath, f.FullPath, ct).ConfigureAwait(false);
                }
                enriched.Add(f with { Width = w, Height = h });
            }

            var keeper = SelectKeeper(enriched);
            var dups = enriched
                .Where(f => !string.Equals(f.FullPath, keeper.FullPath, GetPathComparison()))
                .OrderBy(f => f.RelativePath, StringComparer.Ordinal)
                .ToList();

            long reclaim = dups.Sum(d => d.Size);
            totalReclaimable += reclaim;
            totalDupCount += dups.Count;
            groups.Add(new DedupeGroup(keeper.ContentKey, keeper.Sha256, keeper.Size, keeper, dups, reclaim));
        }

        groups.Sort((a, b) => string.CompareOrdinal(a.Keeper.RelativePath, b.Keeper.RelativePath));

        string? trashSessionDir = null;
        string? logPath = null;
        var moves = new List<DedupeMoveEntry>();
        long movedBytes = 0;

        if (!options.DryRun && options.MoveToTrash && groups.Count > 0)
        {
            DateTimeOffset now = options.Clock?.Invoke() ?? DateTimeOffset.UtcNow;
            string stamp = now.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            trashSessionDir = !string.IsNullOrWhiteSpace(options.TrashDir)
                ? Path.GetFullPath(options.TrashDir)
                : Path.Combine(rootFull, ".nwzl_trash", stamp);
            logPath = !string.IsNullOrWhiteSpace(options.LogFile)
                ? Path.GetFullPath(options.LogFile)
                : Path.Combine(trashSessionDir, "dedupe-log.json");

            var logDoc = new DedupeLogDocument
            {
                Version = 1,
                CreatedAt = now.ToString("o", CultureInfo.InvariantCulture),
                LibraryRoot = rootFull,
                TrashDir = trashSessionDir,
                Moves = moves,
            };

            foreach (var group in groups)
            {
                foreach (var dup in group.Duplicates)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        string relOs = dup.RelativePath.Replace('/', Path.DirectorySeparatorChar);
                        string desiredDest = Path.Combine(trashSessionDir, relOs);
                        string destDir = Path.GetDirectoryName(desiredDest) ?? trashSessionDir;
                        Directory.CreateDirectory(destDir);

                        string finalDest = PickCollisionFreePath(desiredDest);
                        File.Move(dup.FullPath, finalDest);

                        var moveEntry = new DedupeMoveEntry(
                            OriginalPath: dup.FullPath,
                            OriginalRelativePath: dup.RelativePath,
                            TrashPath: finalDest,
                            ContentKey: dup.ContentKey,
                            Sha256: dup.Sha256,
                            Size: dup.Size,
                            KeeperRelativePath: group.Keeper.RelativePath,
                            MovedAt: now.ToString("o", CultureInfo.InvariantCulture));
                        moves.Add(moveEntry);
                        movedBytes += dup.Size;

                        // Persist incrementally so an interrupt never loses undo mappings.
                        AtomicFile.WriteJson(logPath, logDoc);
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"Move failed ({dup.RelativePath}): {ex.Message}");
                    }
                }
            }
        }

        return new DedupeResult
        {
            Scanned = scanned.Count,
            GroupCount = groups.Count,
            DuplicateFileCount = totalDupCount,
            ReclaimableBytes = totalReclaimable,
            DryRun = options.DryRun,
            MovedCount = moves.Count,
            MovedBytes = movedBytes,
            TrashDir = trashSessionDir,
            LogPath = logPath,
            Groups = groups,
            Moves = moves,
            Errors = errors,
        };
    }

    /// <summary>
    /// Deterministically selects the best keeper from a non-empty duplicate group:
    /// higher resolution (W*H), larger file size, non-duplicate-marked filename, shorter stem/filename,
    /// then ordinal lexicographic relative path.
    /// </summary>
    public static DedupeFileInfo SelectKeeper(IReadOnlyList<DedupeFileInfo> group)
    {
        if (group is null || group.Count == 0)
            throw new ArgumentException("Duplicate group must contain at least one item.", nameof(group));

        return group
            .OrderByDescending(f => (long)Math.Max(0, f.Width) * Math.Max(0, f.Height))
            .ThenByDescending(f => f.Size)
            .ThenBy(f => HasDuplicateMarker(f.FileName) ? 1 : 0)
            .ThenBy(f => Path.GetFileNameWithoutExtension(f.FileName).Length)
            .ThenBy(f => f.FileName.Length)
            .ThenBy(f => f.RelativePath, StringComparer.Ordinal)
            .First();
    }

    /// <summary>Returns true when the filename contains common duplicate/copy markers such as <c>(dup)</c>.</summary>
    public static bool HasDuplicateMarker(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        string stem = Path.GetFileNameWithoutExtension(fileName);
        foreach (string marker in DuplicateMarkers)
        {
            if (stem.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return stem.EndsWith(" copy", StringComparison.OrdinalIgnoreCase);
    }

    private static List<DedupeFileInfo> ScanVideos(
        string rootFull,
        string? explicitTrashNorm,
        DedupeOptions options,
        List<string> errors)
    {
        var result = new List<DedupeFileInfo>();
        if (!Directory.Exists(rootFull)) return result;

        var skipSet = new HashSet<string>(options.SkipDirs ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        var extSet = new HashSet<string>(
            (options.AllowedExtensions ?? new List<string>()).Select(e => e.StartsWith('.') ? e : "." + e),
            StringComparer.OrdinalIgnoreCase);
        StringComparison cmp = GetPathComparison();

        var stack = new Stack<string>();
        stack.Push(rootFull);

        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(dir); }
            catch { continue; }

            foreach (string sub in subDirs)
            {
                string name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;
                if (string.Equals(dir, rootFull, cmp) && skipSet.Contains(name)) continue;
                if (explicitTrashNorm is not null
                    && string.Equals(Path.GetFullPath(sub).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), explicitTrashNorm, cmp))
                    continue;
                stack.Push(sub);
            }

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); }
            catch { continue; }

            foreach (string file in files)
            {
                string name = Path.GetFileName(file);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;
                if (name.EndsWith(".dlstate.json", StringComparison.OrdinalIgnoreCase)) continue;
                if (File.Exists(file + ".dlstate.json")) continue;
                if (!extSet.Contains(Path.GetExtension(name))) continue;

                try
                {
                    var (key, size, mtime) = ContentFingerprint.ComputeContentKey(file);
                    string rel = ContentFingerprint.NormalizeRelativePath(Path.GetRelativePath(rootFull, file));
                    result.Add(new DedupeFileInfo(file, rel, name, size, mtime, 0, 0, key, key));
                }
                catch (Exception ex)
                {
                    errors.Add($"Scan failed ({file}): {ex.Message}");
                }
            }
        }

        result.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        return result;
    }

    private static async Task<(int Width, int Height)> ProbeDimensionsAsync(
        string ffprobePath,
        string videoPath,
        CancellationToken ct)
    {
        try
        {
            var args = new[]
            {
                "-v", "error",
                "-select_streams", "v:0",
                "-show_entries", "stream=width,height",
                "-of", "json",
                videoPath,
            };
            var res = await ProcessProbe.RunCaptureAsync(ffprobePath, args, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StdOut))
                return (0, 0);

            using var doc = JsonDocument.Parse(res.StdOut);
            if (doc.RootElement.TryGetProperty("streams", out var streams)
                && streams.ValueKind == JsonValueKind.Array
                && streams.GetArrayLength() > 0)
            {
                var s = streams[0];
                int w = s.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out int wi) ? wi : 0;
                int h = s.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out int hi) ? hi : 0;
                return (w, h);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Ignore probe errors; keeper selection falls back cleanly to size/name/path.
        }
        return (0, 0);
    }

    private static string PickCollisionFreePath(string desiredPath)
    {
        if (!File.Exists(desiredPath)) return desiredPath;
        string dir = Path.GetDirectoryName(desiredPath) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(desiredPath);
        string ext = Path.GetExtension(desiredPath);
        int n = 2;
        while (true)
        {
            string candidate = Path.Combine(dir, $"{stem}-{n}{ext}");
            if (!File.Exists(candidate)) return candidate;
            n++;
        }
    }

    private static readonly JsonSerializerOptions LogReadOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// Restores duplicate files previously moved to trash by <see cref="RunAsync"/>.
    /// Defaults to dry-run unless <see cref="DedupeRestoreOptions.Apply"/> is <c>true</c>.
    /// Never overwrites existing files and rejects restore targets outside <see cref="DedupeRestoreOptions.LibraryRoot"/>.
    /// </summary>
    public static Task<DedupeRestoreResult> RestoreAsync(
        DedupeRestoreOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.LibraryRoot) && string.IsNullOrWhiteSpace(options.LogFile))
            throw new ArgumentException("LibraryRoot or LogFile is required.", nameof(options));

        bool dryRun = !options.Apply;
        var errors = new List<string>();
        var items = new List<DedupeRestoreEntryResult>();
        var discoveredLogs = new List<(string LogPath, string Batch, DateTimeOffset CreatedAt, DedupeLogDocument Doc)>();

        if (!string.IsNullOrWhiteSpace(options.LogFile))
        {
            string explicitPath = Path.GetFullPath(options.LogFile);
            if (!File.Exists(explicitPath))
            {
                errors.Add($"Dedupe log not found: {explicitPath}");
                return Task.FromResult(new DedupeRestoreResult
                {
                    DryRun = dryRun,
                    Errors = errors,
                });
            }

            if (TryLoadDedupeLog(explicitPath, errors, out var doc))
            {
                string batch = Path.GetFileName(Path.GetDirectoryName(explicitPath) ?? "") ?? "";
                DateTimeOffset createdAt = ParseCreatedAt(doc.CreatedAt);
                discoveredLogs.Add((explicitPath, batch, createdAt, doc));
            }
        }
        else
        {
            string rootFull = Path.GetFullPath(options.LibraryRoot);
            string trashRoot = Path.Combine(rootFull, ".nwzl_trash");
            var candidatePaths = new List<string>();

            if (Directory.Exists(trashRoot))
            {
                string topLog = Path.Combine(trashRoot, "dedupe-log.json");
                if (File.Exists(topLog))
                    candidatePaths.Add(topLog);

                try
                {
                    foreach (string subDir in Directory.EnumerateDirectories(trashRoot))
                    {
                        string subLog = Path.Combine(subDir, "dedupe-log.json");
                        if (File.Exists(subLog))
                            candidatePaths.Add(subLog);
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"Failed scanning trash directory ({trashRoot}): {ex.Message}");
                }
            }

            foreach (string logPath in candidatePaths)
            {
                if (TryLoadDedupeLog(logPath, errors, out var doc))
                {
                    string batch = Path.GetFileName(Path.GetDirectoryName(logPath) ?? "") ?? "";
                    DateTimeOffset createdAt = ParseCreatedAt(doc.CreatedAt);
                    discoveredLogs.Add((logPath, batch, createdAt, doc));
                }
            }

            discoveredLogs.Sort((a, b) =>
            {
                int cmp = b.CreatedAt.CompareTo(a.CreatedAt);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(b.Batch, a.Batch);
            });

            if (!string.IsNullOrWhiteSpace(options.Batch))
            {
                string wantedBatch = options.Batch.Trim();
                discoveredLogs = discoveredLogs
                    .Where(l => string.Equals(l.Batch, wantedBatch, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
        }

        List<(string LogPath, string Batch, DateTimeOffset CreatedAt, DedupeLogDocument Doc)> selectedLogs;
        if (options.All)
        {
            selectedLogs = discoveredLogs;
        }
        else if (discoveredLogs.Count == 0)
        {
            selectedLogs = new List<(string, string, DateTimeOffset, DedupeLogDocument)>();
        }
        else
        {
            var latestPending = discoveredLogs.FirstOrDefault(l =>
                l.Doc.Moves.Any(m => string.IsNullOrWhiteSpace(m.RestoredAt)));
            selectedLogs = latestPending.LogPath is not null
                ? new List<(string, string, DateTimeOffset, DedupeLogDocument)> { latestPending }
                : new List<(string, string, DateTimeOffset, DedupeLogDocument)> { discoveredLogs[0] };
        }

        int totalCandidates = 0;
        int restoredCount = 0;
        long restoredBytes = 0;
        int skippedCount = 0;
        int failedCount = 0;
        var logPaths = new List<string>(selectedLogs.Count);

        foreach (var (logPath, batch, _, doc) in selectedLogs)
        {
            ct.ThrowIfCancellationRequested();
            logPaths.Add(logPath);

            string? effectiveRoot = !string.IsNullOrWhiteSpace(options.LibraryRoot)
                ? Path.GetFullPath(options.LibraryRoot)
                : (!string.IsNullOrWhiteSpace(doc.LibraryRoot) ? Path.GetFullPath(doc.LibraryRoot) : null);

            for (int i = doc.Moves.Count - 1; i >= 0; i--)
            {
                ct.ThrowIfCancellationRequested();
                var entry = doc.Moves[i];
                if (!string.IsNullOrWhiteSpace(entry.RestoredAt))
                    continue;

                totalCandidates++;

                if (string.IsNullOrWhiteSpace(effectiveRoot))
                {
                    string msg = $"Cannot verify LibraryRoot for restore entry ({entry.OriginalPath}).";
                    errors.Add(msg);
                    failedCount++;
                    items.Add(new DedupeRestoreEntryResult(entry.OriginalPath, entry.TrashPath, "failed", batch, entry.Size, msg));
                    continue;
                }

                if (string.IsNullOrWhiteSpace(entry.OriginalPath))
                {
                    string msg = "OriginalPath is empty in dedupe log.";
                    errors.Add(msg);
                    failedCount++;
                    items.Add(new DedupeRestoreEntryResult(entry.OriginalPath, entry.TrashPath, "failed", batch, entry.Size, msg));
                    continue;
                }

                string origFull = Path.IsPathRooted(entry.OriginalPath)
                    ? Path.GetFullPath(entry.OriginalPath)
                    : Path.GetFullPath(Path.Combine(effectiveRoot, entry.OriginalPath));

                if (!IsPathStrictlyInsideRoot(origFull, effectiveRoot))
                {
                    string msg = $"Rejected path traversal outside LibraryRoot: {entry.OriginalPath}";
                    errors.Add(msg);
                    failedCount++;
                    items.Add(new DedupeRestoreEntryResult(entry.OriginalPath, entry.TrashPath, "failed", batch, entry.Size, msg));
                    continue;
                }

                string trashFull = string.IsNullOrWhiteSpace(entry.TrashPath) ? "" : Path.GetFullPath(entry.TrashPath);
                if (string.IsNullOrEmpty(trashFull) || !File.Exists(trashFull))
                {
                    skippedCount++;
                    items.Add(new DedupeRestoreEntryResult(origFull, entry.TrashPath, "missing_trash", batch, entry.Size));
                    continue;
                }

                if (File.Exists(origFull))
                {
                    skippedCount++;
                    items.Add(new DedupeRestoreEntryResult(origFull, trashFull, "skipped_conflict", batch, entry.Size));
                    continue;
                }

                if (dryRun)
                {
                    items.Add(new DedupeRestoreEntryResult(origFull, trashFull, "would_restore", batch, entry.Size));
                    continue;
                }

                try
                {
                    string? parentDir = Path.GetDirectoryName(origFull);
                    if (!string.IsNullOrEmpty(parentDir))
                        Directory.CreateDirectory(parentDir);

                    File.Move(trashFull, origFull, overwrite: false);
                    doc.Moves[i] = entry with { RestoredAt = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture) };
                    AtomicFile.WriteJson(logPath, doc);

                    restoredCount++;
                    restoredBytes += entry.Size;
                    items.Add(new DedupeRestoreEntryResult(origFull, trashFull, "restored", batch, entry.Size));
                }
                catch (Exception ex)
                {
                    string msg = $"Restore failed ({entry.OriginalPath}): {ex.Message}";
                    errors.Add(msg);
                    failedCount++;
                    items.Add(new DedupeRestoreEntryResult(origFull, trashFull, "failed", batch, entry.Size, msg));
                }
            }
        }

        return Task.FromResult(new DedupeRestoreResult
        {
            DryRun = dryRun,
            BatchesProcessed = selectedLogs.Count,
            TotalCandidates = totalCandidates,
            RestoredCount = restoredCount,
            RestoredBytes = restoredBytes,
            SkippedCount = skippedCount,
            FailedCount = failedCount,
            LogPaths = logPaths,
            Items = items,
            Errors = errors,
        });
    }

    private static bool TryLoadDedupeLog(string logPath, List<string> errors, out DedupeLogDocument doc)
    {
        doc = new DedupeLogDocument();
        try
        {
            string text = File.ReadAllText(logPath);
            var parsed = JsonSerializer.Deserialize<DedupeLogDocument>(text, LogReadOpts);
            if (parsed is null)
            {
                errors.Add($"Empty dedupe log: {logPath}");
                return false;
            }
            parsed.Moves ??= new List<DedupeMoveEntry>();
            doc = parsed;
            return true;
        }
        catch (Exception ex)
        {
            errors.Add($"Failed reading dedupe log ({logPath}): {ex.Message}");
            return false;
        }
    }

    private static DateTimeOffset ParseCreatedAt(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw)
            && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal, out var dto))
            return dto;
        return DateTimeOffset.MinValue;
    }

    private static bool IsPathStrictlyInsideRoot(string candidateFullPath, string rootFullPath)
    {
        string normRoot = Path.GetFullPath(rootFullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string prefix = normRoot + Path.DirectorySeparatorChar;
        string normCandidate = Path.GetFullPath(candidateFullPath);
        return normCandidate.StartsWith(prefix, GetPathComparison());
    }

    private static StringComparison GetPathComparison()
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
