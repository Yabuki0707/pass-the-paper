using System.Text;
using System.Text.Json;
using Nwzl.Core.Common;
using Nwzl.Core.Config;

namespace Nwzl.Core.Media;

/// <summary>Options controlling archive reconciliation (JSON + UTF-8-BOM CSV).</summary>
public sealed class ArchiveBuildOptions
{
    public string ShareId { get; set; } = "";
    public string LinksFile { get; set; } = "";
    public string DuplicatesFile { get; set; } = "";
    public string ShareTimesFile { get; set; } = "";
    public string LibraryRoot { get; set; } = "";
    public string StateDir { get; set; } = "";
    public string RenameLogFile { get; set; } = "";
    public string ArchiveFile { get; set; } = "";
    public string ArchiveCsvFile { get; set; } = "";
    public string? FfmpegDir { get; set; }
    public bool UseFfprobe { get; set; } = true;
    public int ProbeTimeoutSeconds { get; set; } = 30;
    public List<string> SkipDirs { get; set; } = new() { "assets", "data", "tools", "state", "web" };

    /// <summary>Optional test seam replacing ffprobe creation_time probing.</summary>
    public Func<string, CancellationToken, Task<string?>>? CreationTimeProber { get; set; }

    public static ArchiveBuildOptions FromConfig(NwzlConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        return new ArchiveBuildOptions
        {
            ShareId = cfg.ShareId,
            LinksFile = cfg.ResolveLinksFile(),
            DuplicatesFile = cfg.ResolveDuplicatesFile(),
            ShareTimesFile = cfg.ResolveShareTimesFile(),
            LibraryRoot = cfg.ResolveLibraryRoot(),
            StateDir = cfg.Resolve(cfg.TitlePipeline.StateDir),
            RenameLogFile = cfg.Resolve(cfg.TitlePipeline.RenameLogFile),
            ArchiveFile = cfg.ResolveArchiveFile(),
            ArchiveCsvFile = cfg.ResolveArchiveCsvFile(),
            FfmpegDir = string.IsNullOrWhiteSpace(cfg.FfmpegDir) ? null : cfg.Resolve(cfg.FfmpegDir),
            SkipDirs = new List<string>(cfg.Manifest.SkipDirs),
        };
    }
}

/// <summary>Single reconciled entry in the download archive.</summary>
public sealed class ArchiveEntry
{
    public string Id { get; set; } = "";
    public string RawName { get; set; } = "";
    public string Folder { get; set; } = "";
    public long Size { get; set; }
    public string Status { get; set; } = "missing";
    public string? DuplicateOf { get; set; }
    public string? LocalPath { get; set; }
    public string? LocalFileName { get; set; }
    public string? ContentKey { get; set; }
    public string? Title { get; set; }
    public string? Summary { get; set; }
    public string? ShareCreatedAt { get; set; }
    public string? MediaCreatedAt { get; set; }
    public long? LocalMtimeUnix { get; set; }
    public long? LocalSize { get; set; }
}

/// <summary>Summary returned after building the archive JSON and CSV files.</summary>
public sealed class ArchiveBuildResult
{
    public string ShareId { get; init; } = "";
    public int Total { get; init; }
    public int Downloaded { get; init; }
    public int SkippedDuplicate { get; init; }
    public int Missing { get; init; }
    public string JsonPath { get; init; } = "";
    public string CsvPath { get; init; } = "";
    public IReadOnlyList<ArchiveEntry> Entries { get; init; } = Array.Empty<ArchiveEntry>();
}

/// <summary>
/// Reconciles share link metadata, duplicate groups, rename logs, title records, and local files
/// into an atomic archive JSON and RFC-4180 UTF-8-with-BOM CSV report.
/// </summary>
public static class ArchiveBuilder
{
    private static readonly UTF8Encoding Utf8Bom = new(encoderShouldEmitUTF8Identifier: true);

    private sealed record LinkItem(string Id, string Name, long Size, string? FolderHint, string? CreatedTime);
    private sealed record RenameRecord(string OldRel, string NewRel, string? ContentKey);
    private sealed record TitleRecord(string ContentKey, string? Title, string? Summary);
    private sealed record CachedCreationTime(string MediaCreatedAt, long? LocalSize, long? LocalMtimeUnix);
    private sealed record LocalFileItem(string FullPath, string RelPath, string Folder, string FileName, long Size, long MtimeUnix);

    public static async Task<ArchiveBuildResult> BuildAsync(
        ArchiveBuildOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.LinksFile) || !File.Exists(options.LinksFile))
            throw new FileNotFoundException("Links file not found.", options.LinksFile);

        var (shareIdFromLinks, links) = LoadLinks(options.LinksFile);
        string shareId = !string.IsNullOrWhiteSpace(shareIdFromLinks) ? shareIdFromLinks : options.ShareId;

        var duplicates = LoadDuplicateMap(options.DuplicatesFile);
        var shareTimes = LoadShareTimes(options.ShareTimesFile);
        var renameLog = LoadRenameLog(options.RenameLogFile);
        var titleRecords = LoadTitleRecords(options.StateDir);
        var prevCache = LoadPreviousArchiveCache(options.ArchiveFile);
        var localFiles = ScanLibraryFiles(options.LibraryRoot, options.SkipDirs);

        string? ffprobePath = options.UseFfprobe && options.CreationTimeProber is null
            ? FfmpegLocator.FindTool("ffprobe", options.FfmpegDir)
            : null;

        var matchedPaths = new HashSet<string>(GetPathComparer());
        var entries = new List<ArchiveEntry>(links.Count);

        // Pass 1: non-duplicate entries claim their local files first so duplicate items cannot hijack them.
        var orderedLinks = links
            .OrderBy(l => duplicates.ContainsKey(l.Id) ? 1 : 0)
            .ToList();

        var entryById = new Dictionary<string, ArchiveEntry>(links.Count, StringComparer.Ordinal);

        foreach (var link in orderedLinks)
        {
            ct.ThrowIfCancellationRequested();

            var entry = new ArchiveEntry
            {
                Id = link.Id,
                RawName = link.Name,
                Folder = link.FolderHint ?? "",
                Size = link.Size,
                ShareCreatedAt = shareTimes.TryGetValue(link.Id, out var st) ? st : link.CreatedTime,
            };

            bool isKnownDup = duplicates.TryGetValue(link.Id, out string? primaryId);
            if (isKnownDup)
                entry.DuplicateOf = primaryId;

            var (local, renameContentKey) = MatchLocalFile(link, renameLog, localFiles, matchedPaths, allowClaimed: false);

            if (local is not null)
            {
                matchedPaths.Add(local.RelPath);
                entry.Status = "downloaded";
                entry.LocalPath = local.RelPath;
                entry.LocalFileName = local.FileName;
                entry.Folder = local.Folder;
                entry.LocalSize = local.Size;
                entry.LocalMtimeUnix = local.MtimeUnix;

                string contentKey = ComputeSafeContentKey(local.FullPath) ?? renameContentKey ?? "";
                if (!string.IsNullOrEmpty(contentKey))
                {
                    entry.ContentKey = contentKey;
                    if (titleRecords.TryGetValue(contentKey, out var tr))
                    {
                        entry.Title = tr.Title;
                        entry.Summary = tr.Summary;
                    }
                }

                entry.MediaCreatedAt = await ResolveCreationTimeAsync(
                    entry,
                    local.FullPath,
                    prevCache,
                    options,
                    ffprobePath,
                    ct).ConfigureAwait(false);
            }
            else if (isKnownDup)
            {
                entry.Status = "skipped_duplicate";
            }
            else
            {
                entry.Status = "missing";
            }

            entryById[link.Id] = entry;
        }

        // Preserve original links.json order.
        foreach (var link in links)
            entries.Add(entryById[link.Id]);

        int downloaded = entries.Count(e => e.Status == "downloaded");
        int skippedDuplicate = entries.Count(e => e.Status == "skipped_duplicate");
        int missing = entries.Count(e => e.Status == "missing");

        var result = new ArchiveBuildResult
        {
            ShareId = shareId,
            Total = entries.Count,
            Downloaded = downloaded,
            SkippedDuplicate = skippedDuplicate,
            Missing = missing,
            JsonPath = string.IsNullOrWhiteSpace(options.ArchiveFile) ? "" : Path.GetFullPath(options.ArchiveFile),
            CsvPath = string.IsNullOrWhiteSpace(options.ArchiveCsvFile) ? "" : Path.GetFullPath(options.ArchiveCsvFile),
            Entries = entries,
        };

        if (!string.IsNullOrWhiteSpace(result.JsonPath))
        {
            var payload = new
            {
                shareId = result.ShareId,
                generatedAt = DateTimeOffset.UtcNow.ToString("o"),
                total = result.Total,
                downloaded = result.Downloaded,
                skippedDuplicate = result.SkippedDuplicate,
                missing = result.Missing,
                entries = result.Entries,
            };
            AtomicFile.WriteJson(result.JsonPath, payload);
        }

        if (!string.IsNullOrWhiteSpace(result.CsvPath))
        {
            string csv = BuildCsv(entries);
            AtomicFile.WriteAllText(result.CsvPath, csv, Utf8Bom);
        }

        return result;
    }

    /// <summary>Escapes a single value according to RFC 4180.</summary>
    public static string EscapeCsvField(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        bool needsQuote = value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0;
        if (!needsQuote) return value;
        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static string BuildCsv(IReadOnlyList<ArchiveEntry> entries)
    {
        var sb = new StringBuilder(Math.Max(256, entries.Count * 128));
        sb.Append("id,status,duplicateOf,rawName,folder,size,localPath,localFileName,contentKey,title,summary,shareCreatedAt,mediaCreatedAt\r\n");

        foreach (var e in entries)
        {
            sb.Append(EscapeCsvField(e.Id)).Append(',');
            sb.Append(EscapeCsvField(e.Status)).Append(',');
            sb.Append(EscapeCsvField(e.DuplicateOf)).Append(',');
            sb.Append(EscapeCsvField(e.RawName)).Append(',');
            sb.Append(EscapeCsvField(e.Folder)).Append(',');
            sb.Append(e.Size.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(',');
            sb.Append(EscapeCsvField(e.LocalPath)).Append(',');
            sb.Append(EscapeCsvField(e.LocalFileName)).Append(',');
            sb.Append(EscapeCsvField(e.ContentKey)).Append(',');
            sb.Append(EscapeCsvField(e.Title)).Append(',');
            sb.Append(EscapeCsvField(e.Summary)).Append(',');
            sb.Append(EscapeCsvField(e.ShareCreatedAt)).Append(',');
            sb.Append(EscapeCsvField(e.MediaCreatedAt)).Append("\r\n");
        }

        return sb.ToString();
    }

    private static async Task<string?> ResolveCreationTimeAsync(
        ArchiveEntry entry,
        string fullPath,
        (Dictionary<string, CachedCreationTime> ByKey, Dictionary<string, CachedCreationTime> ByPath, Dictionary<string, CachedCreationTime> ById) cache,
        ArchiveBuildOptions options,
        string? ffprobePath,
        CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(entry.ContentKey) && cache.ByKey.TryGetValue(entry.ContentKey, out var byKey))
            return byKey.MediaCreatedAt;

        if (!string.IsNullOrEmpty(entry.LocalPath)
            && cache.ByPath.TryGetValue(entry.LocalPath, out var byPath)
            && byPath.LocalSize == entry.LocalSize
            && byPath.LocalMtimeUnix == entry.LocalMtimeUnix)
        {
            return byPath.MediaCreatedAt;
        }

        if (cache.ById.TryGetValue(entry.Id, out var byId)
            && byId.LocalSize == entry.LocalSize
            && byId.LocalMtimeUnix == entry.LocalMtimeUnix)
        {
            return byId.MediaCreatedAt;
        }

        if (options.CreationTimeProber is not null)
        {
            try
            {
                return await options.CreationTimeProber(fullPath, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        if (string.IsNullOrEmpty(ffprobePath))
            return null;

        return await ProbeCreationTimeAsync(
            ffprobePath,
            fullPath,
            TimeSpan.FromSeconds(Math.Clamp(options.ProbeTimeoutSeconds, 5, 300)),
            ct).ConfigureAwait(false);
    }

    private static async Task<string?> ProbeCreationTimeAsync(
        string ffprobePath,
        string filePath,
        TimeSpan timeout,
        CancellationToken ct)
    {
        try
        {
            var args = new[]
            {
                "-v", "error",
                "-show_entries", "format_tags=creation_time:stream_tags=creation_time",
                "-of", "json",
                filePath,
            };
            var res = await ProcessProbe.RunCaptureAsync(ffprobePath, args, timeout, ct).ConfigureAwait(false);
            if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StdOut))
                return null;

            using var doc = JsonDocument.Parse(res.StdOut);
            var root = doc.RootElement;
            if (TryGetTagString(root, "format", "creation_time", out string? fmtTime))
                return fmtTime;

            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in streams.EnumerateArray())
                {
                    if (s.TryGetProperty("tags", out var tags) && TryGetPropertyIgnoreCase(tags, "creation_time", out var t))
                    {
                        string? val = t.GetString();
                        if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Creation time is optional metadata.
        }

        return null;
    }

    private static (LocalFileItem? Item, string? RenameContentKey) MatchLocalFile(
        LinkItem link,
        (Dictionary<string, RenameRecord> ByOldRel, Dictionary<string, List<RenameRecord>> ByOldName) renameLog,
        (Dictionary<string, LocalFileItem> ByRel, Dictionary<string, List<LocalFileItem>> ByName) localFiles,
        HashSet<string> matchedPaths,
        bool allowClaimed)
    {
        // 1. Follow rename-log chain by folder/name if known.
        if (!string.IsNullOrWhiteSpace(link.FolderHint))
        {
            string oldRel = ContentFingerprint.NormalizeRelativePath($"{link.FolderHint}/{link.Name}");
            if (TryFollowRenameChain(oldRel, renameLog.ByOldRel, out var finalRel, out var ck)
                && localFiles.ByRel.TryGetValue(finalRel, out var item)
                && (allowClaimed || !matchedPaths.Contains(item.RelPath)))
            {
                return (item, ck);
            }
        }

        // 2. Follow rename-log by raw filename across any folder.
        if (renameLog.ByOldName.TryGetValue(link.Name, out var renameCandidates))
        {
            LocalFileItem? best = null;
            string? bestCk = null;
            foreach (var rec in renameCandidates)
            {
                TryFollowRenameChain(rec.OldRel, renameLog.ByOldRel, out var finalRel, out var chainCk);
                if (!localFiles.ByRel.TryGetValue(finalRel, out var item)) continue;
                if (!allowClaimed && matchedPaths.Contains(item.RelPath)) continue;

                if (item.Size == link.Size)
                    return (item, chainCk ?? rec.ContentKey);

                if (best is null)
                {
                    best = item;
                    bestCk = chainCk ?? rec.ContentKey;
                }
            }
            if (best is not null)
                return (best, bestCk);
        }

        // 3. Fallback to raw filename located under any non-skipped directory in LibraryRoot.
        if (localFiles.ByName.TryGetValue(link.Name, out var rawCandidates))
        {
            var available = rawCandidates
                .Where(c => allowClaimed || !matchedPaths.Contains(c.RelPath))
                .ToList();

            var exactSize = available.FirstOrDefault(c => link.Size > 0 && c.Size == link.Size);
            if (exactSize is not null)
                return (exactSize, null);

            if (!string.IsNullOrWhiteSpace(link.FolderHint))
            {
                var folderMatch = available.FirstOrDefault(c =>
                    string.Equals(c.Folder, link.FolderHint, GetPathComparison()));
                if (folderMatch is not null)
                    return (folderMatch, null);
            }

            if (available.Count > 0)
                return (available[0], null);
        }

        return (null, null);
    }

    private static bool TryFollowRenameChain(
        string startOldRel,
        Dictionary<string, RenameRecord> byOldRel,
        out string finalRel,
        out string? contentKey)
    {
        finalRel = startOldRel;
        contentKey = null;
        if (!byOldRel.TryGetValue(startOldRel, out var current))
            return false;

        var visited = new HashSet<string>(GetPathComparer()) { startOldRel };
        for (int hops = 0; hops < 16; hops++)
        {
            if (!string.IsNullOrEmpty(current.ContentKey))
                contentKey = current.ContentKey;
            finalRel = current.NewRel;
            if (!visited.Add(finalRel))
                break;
            if (!byOldRel.TryGetValue(finalRel, out current!))
                break;
        }
        return true;
    }

    private static string? ComputeSafeContentKey(string fullPath)
    {
        try
        {
            return ContentFingerprint.ComputeContentKey(fullPath).Key;
        }
        catch
        {
            return null;
        }
    }

    private static (string ShareId, List<LinkItem> Links) LoadLinks(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        string shareId = TryGetString(root, "shareId") ?? "";
        var list = new List<LinkItem>();

        if (!TryGetPropertyIgnoreCase(root, "files", out var files) || files.ValueKind != JsonValueKind.Array)
            return (shareId, list);

        foreach (var el in files.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            string id = TryGetString(el, "id") ?? "";
            string name = TryGetString(el, "name") ?? "";
            long size = TryGetInt64(el, "size");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
                continue;

            string? folderHint = TryGetString(el, "folder") ?? TryGetString(el, "dir");
            string? createdTime = TryGetString(el, "created_time") ?? TryGetString(el, "createdTime");
            list.Add(new LinkItem(id, name, size, folderHint, createdTime));
        }

        return (shareId, list);
    }

    private static Dictionary<string, string> LoadDuplicateMap(string path)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return map;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!TryGetPropertyIgnoreCase(doc.RootElement, "groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
                return map;

            foreach (var g in groups.EnumerateArray())
            {
                if (g.ValueKind != JsonValueKind.Object) continue;
                string? primary = TryGetPropertyIgnoreCase(g, "primary", out var pEl) ? ExtractId(pEl) : null;
                if (string.IsNullOrWhiteSpace(primary)) continue;

                if (!TryGetPropertyIgnoreCase(g, "duplicates", out var dups) || dups.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var d in dups.EnumerateArray())
                {
                    string? dupId = ExtractId(d);
                    if (!string.IsNullOrWhiteSpace(dupId) && !string.Equals(dupId, primary, StringComparison.Ordinal))
                        map[dupId] = primary;
                }
            }
        }
        catch
        {
            // Malformed duplicates file is treated as empty.
        }

        return map;
    }

    private static string? ExtractId(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.String)
            return el.GetString();
        if (el.ValueKind == JsonValueKind.Object)
            return TryGetString(el, "id");
        return null;
    }

    private static Dictionary<string, string> LoadShareTimes(string path)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return map;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (TryGetPropertyIgnoreCase(root, "files", out var files))
                    ReadShareTimeNode(files, map);
                else if (TryGetPropertyIgnoreCase(root, "items", out var items))
                    ReadShareTimeNode(items, map);
                else
                    ReadShareTimeNode(root, map);
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                ReadShareTimeNode(root, map);
            }
        }
        catch
        {
            // Malformed share times file is treated as empty.
        }

        return map;
    }

    private static void ReadShareTimeNode(JsonElement node, Dictionary<string, string> map)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in node.EnumerateObject())
            {
                string? time = ExtractTimeValue(prop.Value);
                if (!string.IsNullOrWhiteSpace(time))
                    map[prop.Name] = time;
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? id = TryGetString(item, "id");
                string? time = ExtractTimeValue(item);
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(time))
                    map[id] = time;
            }
        }
    }

    private static string? ExtractTimeValue(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.String)
            return el.GetString()?.Trim();
        if (el.ValueKind == JsonValueKind.Object)
        {
            return TryGetString(el, "created_time")
                ?? TryGetString(el, "createdTime")
                ?? TryGetString(el, "shareCreatedAt")
                ?? TryGetString(el, "shareTime")
                ?? TryGetString(el, "time");
        }
        return null;
    }

    private static (Dictionary<string, RenameRecord> ByOldRel, Dictionary<string, List<RenameRecord>> ByOldName) LoadRenameLog(string path)
    {
        var byOldRel = new Dictionary<string, RenameRecord>(GetPathComparer());
        var byOldName = new Dictionary<string, List<RenameRecord>>(GetPathComparer());

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return (byOldRel, byOldName);

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!TryGetPropertyIgnoreCase(doc.RootElement, "entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
                return (byOldRel, byOldName);

            foreach (var e in entries.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                string? oldRel = TryGetString(e, "old");
                string? newRel = TryGetString(e, "new");
                if (string.IsNullOrWhiteSpace(oldRel) || string.IsNullOrWhiteSpace(newRel)) continue;

                string normOld = ContentFingerprint.NormalizeRelativePath(oldRel);
                string normNew = ContentFingerprint.NormalizeRelativePath(newRel);
                string? contentKey = TryGetString(e, "contentKey");

                var rec = new RenameRecord(normOld, normNew, contentKey);
                byOldRel[normOld] = rec;

                int slash = normOld.LastIndexOf('/');
                string oldName = slash >= 0 ? normOld[(slash + 1)..] : normOld;
                if (!byOldName.TryGetValue(oldName, out var list))
                {
                    list = new List<RenameRecord>();
                    byOldName[oldName] = list;
                }
                list.Add(rec);
            }
        }
        catch
        {
            // Malformed rename log is treated as empty.
        }

        return (byOldRel, byOldName);
    }

    private static Dictionary<string, TitleRecord> LoadTitleRecords(string stateDir)
    {
        var records = new Dictionary<string, TitleRecord>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(stateDir) || !Directory.Exists(stateDir))
            return records;

        foreach (string file in Directory.EnumerateFiles(stateDir, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                string? status = TryGetString(root, "status");
                if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
                    continue;

                string? contentKey = TryGetString(root, "contentKey");
                if (string.IsNullOrWhiteSpace(contentKey))
                    contentKey = Path.GetFileNameWithoutExtension(file);

                string? title = TryGetString(root, "title");
                string? summary = TryGetString(root, "summary");
                if (!string.IsNullOrWhiteSpace(contentKey) && (!string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(summary)))
                {
                    records[contentKey] = new TitleRecord(contentKey, title, summary);
                }
            }
            catch
            {
                // Skip unreadable or corrupt state records.
            }
        }

        return records;
    }

    private static (Dictionary<string, CachedCreationTime> ByKey, Dictionary<string, CachedCreationTime> ByPath, Dictionary<string, CachedCreationTime> ById) LoadPreviousArchiveCache(string path)
    {
        var byKey = new Dictionary<string, CachedCreationTime>(StringComparer.Ordinal);
        var byPath = new Dictionary<string, CachedCreationTime>(GetPathComparer());
        var byId = new Dictionary<string, CachedCreationTime>(StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return (byKey, byPath, byId);

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!TryGetPropertyIgnoreCase(doc.RootElement, "entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
                return (byKey, byPath, byId);

            foreach (var e in entries.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                string? created = TryGetString(e, "mediaCreatedAt");
                if (string.IsNullOrWhiteSpace(created)) continue;

                long? localSize = TryGetNullableInt64(e, "localSize");
                long? localMtime = TryGetNullableInt64(e, "localMtimeUnix");
                var item = new CachedCreationTime(created, localSize, localMtime);

                string? ck = TryGetString(e, "contentKey");
                if (!string.IsNullOrWhiteSpace(ck)) byKey[ck] = item;

                string? localPath = TryGetString(e, "localPath");
                if (!string.IsNullOrWhiteSpace(localPath)) byPath[ContentFingerprint.NormalizeRelativePath(localPath)] = item;

                string? id = TryGetString(e, "id");
                if (!string.IsNullOrWhiteSpace(id)) byId[id] = item;
            }
        }
        catch
        {
            // Ignore corrupt prior archive cache.
        }

        return (byKey, byPath, byId);
    }

    private static (Dictionary<string, LocalFileItem> ByRel, Dictionary<string, List<LocalFileItem>> ByName) ScanLibraryFiles(
        string libraryRoot,
        IReadOnlyCollection<string> skipDirs)
    {
        var byRel = new Dictionary<string, LocalFileItem>(GetPathComparer());
        var byName = new Dictionary<string, List<LocalFileItem>>(GetPathComparer());

        if (string.IsNullOrWhiteSpace(libraryRoot) || !Directory.Exists(libraryRoot))
            return (byRel, byName);

        var skipSet = new HashSet<string>(skipDirs ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        stack.Push(Path.GetFullPath(libraryRoot));
        string rootFull = Path.GetFullPath(libraryRoot);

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
                if (string.Equals(dir, rootFull, GetPathComparison()) && skipSet.Contains(name)) continue;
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

                FileInfo fi;
                try { fi = new FileInfo(file); }
                catch { continue; }

                string rel = ContentFingerprint.NormalizeRelativePath(Path.GetRelativePath(rootFull, file));
                int slash = rel.LastIndexOf('/');
                string folder = slash > 0 ? rel[..slash] : "";
                long mtimeUnix = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();

                var item = new LocalFileItem(file, rel, folder, name, fi.Length, mtimeUnix);
                byRel[rel] = item;
                if (!byName.TryGetValue(name, out var list))
                {
                    list = new List<LocalFileItem>();
                    byName[name] = list;
                }
                list.Add(item);
            }
        }

        return (byRel, byName);
    }

    private static bool TryGetTagString(JsonElement root, string section, string tagName, out string? value)
    {
        value = null;
        if (!TryGetPropertyIgnoreCase(root, section, out var sec) || sec.ValueKind != JsonValueKind.Object)
            return false;
        if (!TryGetPropertyIgnoreCase(sec, "tags", out var tags) || tags.ValueKind != JsonValueKind.Object)
            return false;
        if (!TryGetPropertyIgnoreCase(tags, tagName, out var el) || el.ValueKind != JsonValueKind.String)
            return false;
        string? s = el.GetString();
        if (string.IsNullOrWhiteSpace(s)) return false;
        value = s.Trim();
        return true;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(name, out value))
                return true;
            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static string? TryGetString(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var el)) return null;
        return el.ValueKind == JsonValueKind.String ? el.GetString() : null;
    }

    private static long TryGetInt64(JsonElement obj, string name)
        => TryGetNullableInt64(obj, name) ?? 0;

    private static long? TryGetNullableInt64(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v)) return v;
        if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long sv)) return sv;
        return null;
    }

    private static StringComparer GetPathComparer()
        => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static StringComparison GetPathComparison()
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
