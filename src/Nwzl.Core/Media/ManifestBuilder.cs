using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nwzl.Core.Common;
using Nwzl.Core.Config;

namespace Nwzl.Core.Media;

/// <summary>Media stream metadata extracted via ffprobe.</summary>
public sealed record MediaProbeInfo(
    double Duration,
    int Width,
    int Height,
    string VCodec,
    string ACodec,
    double Fps,
    long Bitrate);

/// <summary>Discovered sibling subtitle track metadata exposed in <c>data/manifest.json</c>.</summary>
public sealed record SubtitleTrack(
    string Lang,
    string Label,
    string Url,
    string Format);

/// <summary>Options controlling manifest, thumbnail, and sprite sheet generation.</summary>
public sealed class ManifestBuildOptions
{
    public string LibraryRoot { get; set; } = "";
    public string DataDir { get; set; } = "";
    public string SummariesFile { get; set; } = "";
    public string? FfmpegDir { get; set; }
    public string LibraryName { get; set; } = "拿我纸来";
    public string LibrarySubtitle { get; set; } = "NWZL";
    public int SpriteFrames { get; set; } = 32;
    public int SpriteCols { get; set; } = 8;
    public int ThumbnailWidth { get; set; } = 800;
    public int ThumbnailHeight { get; set; } = 450;
    public int SpriteWidth { get; set; } = 192;
    public int SpriteHeight { get; set; } = 108;
    public int Concurrency { get; set; } = 4;
    public bool Incremental { get; set; } = true;
    public bool PruneStaleAssets { get; set; } = true;
    public int ProbeTimeoutSeconds { get; set; } = 30;
    public int FfmpegTimeoutSeconds { get; set; } = 180;
    public List<string> SkipDirs { get; set; } = new() { "assets", "data", "tools", "state", "web" };
    public List<string> AllowedExtensions { get; set; } = new()
    {
        ".mp4", ".m4v", ".webm", ".mkv", ".mov", ".avi", ".flv", ".ts", ".wmv", ".mpg", ".mpeg", ".3gp",
    };

    /// <summary>Optional test seam replacing ffprobe metadata probing.</summary>
    public Func<string, CancellationToken, Task<MediaProbeInfo?>>? MediaProber { get; set; }

    /// <summary>Optional test seam replacing thumbnail generation (videoPath, outPath, probe, opts, ct).</summary>
    public Func<string, string, MediaProbeInfo, ManifestBuildOptions, CancellationToken, Task<bool>>? ThumbnailGenerator { get; set; }

    /// <summary>Optional test seam replacing sprite sheet generation (videoPath, outPath, probe, opts, ct).</summary>
    public Func<string, string, MediaProbeInfo, ManifestBuildOptions, CancellationToken, Task<bool>>? SpriteGenerator { get; set; }

    /// <summary>Optional test seam replacing file fingerprinting (allows testing Int64 sizes without huge files).</summary>
    public Func<string, (string Key, long Size, long MtimeUnix)>? FingerprintProvider { get; set; }

    public static ManifestBuildOptions FromConfig(NwzlConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        return new ManifestBuildOptions
        {
            LibraryRoot = cfg.ResolveLibraryRoot(),
            DataDir = cfg.Resolve(cfg.Manifest.DataDir),
            SummariesFile = cfg.Resolve(cfg.TitlePipeline.SummariesFile),
            FfmpegDir = string.IsNullOrWhiteSpace(cfg.FfmpegDir) ? null : cfg.Resolve(cfg.FfmpegDir),
            LibraryName = cfg.Manifest.LibraryName,
            LibrarySubtitle = cfg.Manifest.LibrarySubtitle,
            SpriteFrames = cfg.Manifest.SpriteFrames,
            SpriteCols = cfg.Manifest.SpriteCols,
            ThumbnailWidth = cfg.Manifest.ThumbnailWidth,
            ThumbnailHeight = cfg.Manifest.ThumbnailHeight,
            SpriteWidth = cfg.Manifest.SpriteWidth,
            SpriteHeight = cfg.Manifest.SpriteHeight,
            Concurrency = cfg.Manifest.Concurrency,
            SkipDirs = new List<string>(cfg.Manifest.SkipDirs),
            AllowedExtensions = new List<string>(cfg.Server.AllowedExtensions),
        };
    }
}

/// <summary>Summary returned after rebuilding <c>data/manifest.json</c>.</summary>
public sealed class ManifestBuildResult
{
    public int TotalVideos { get; init; }
    public int Reused { get; init; }
    public int Processed { get; init; }
    public int Failed { get; init; }
    public int PrunedImages { get; init; }
    public int SourcesCount { get; init; }
    public string ManifestPath { get; init; } = "";
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
    public double ElapsedSeconds { get; init; }
}

/// <summary>
/// Cross-platform pure-C# manifest generator replacing legacy <c>build-manifest.ps1</c>.
/// Uses Int64 sizes/bitrates, collision-free IDs via <see cref="ContentFingerprint.AssignManifestIds"/>,
/// single-pass ffmpeg sprite tiling, incremental caching, browser codec compatibility checks, and atomic writes.
/// </summary>
public static class ManifestBuilder
{
    private static readonly Regex LeadingEpisodeRegex = new(@"^(\d{1,3})(?:[_\-\s.]|$)", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex SubtitleLangRegex = new(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,19}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly Dictionary<string, string> SubtitleLanguageLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh"] = "中文",
        ["zh-cn"] = "简体中文",
        ["zh-hans"] = "简体中文",
        ["chs"] = "简体中文",
        ["sc"] = "简体中文",
        ["zh-tw"] = "繁體中文",
        ["zh-hk"] = "繁體中文",
        ["zh-hant"] = "繁體中文",
        ["cht"] = "繁體中文",
        ["tc"] = "繁體中文",
        ["en"] = "English",
        ["en-us"] = "English",
        ["en-gb"] = "English",
        ["eng"] = "English",
        ["ja"] = "日本語",
        ["jp"] = "日本語",
        ["jpn"] = "日本語",
        ["ko"] = "한국어",
        ["kr"] = "한국어",
        ["kor"] = "한국어",
        ["fr"] = "Français",
        ["fra"] = "Français",
        ["fre"] = "Français",
        ["de"] = "Deutsch",
        ["deu"] = "Deutsch",
        ["ger"] = "Deutsch",
        ["es"] = "Español",
        ["spa"] = "Español",
        ["ru"] = "Русский",
        ["rus"] = "Русский",
    };

    private static readonly HashSet<string> IncompatibleCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "hevc", "h265", "hev1", "hvc1",
        "mpeg4", "msmpeg4", "msmpeg4v1", "msmpeg4v2", "msmpeg4v3",
        "mpeg2video", "mpeg1video",
        "vc1", "xvid", "divx", "flv1",
        "rv30", "rv40", "prores", "dnxhd",
    };

    private sealed record ScannedVideo(
        string FullPath,
        string RelativePath,
        string SourceId,
        string FileName,
        string ContentKey,
        long Size,
        long MtimeUnix);

    private sealed record CachedVideoEntry(
        string Id,
        long Size,
        long MtimeUnix,
        double Duration,
        int Width,
        int Height,
        string VCodec,
        string ACodec,
        double Fps,
        long Bitrate,
        bool HasPoster,
        bool HasSprite,
        bool Ok,
        string Error);

    private sealed record SummaryEntry(string? Title, string? Summary, List<string>? Tags);

    private sealed class ManifestVideoItem
    {
        public string Id { get; set; } = "";
        public string ContentKey { get; set; } = "";
        public bool IsDuplicate { get; set; }
        public string Src { get; set; } = "";
        public string SrcName { get; set; } = "";
        public string Rel { get; set; } = "";
        public string File { get; set; } = "";
        public string Title { get; set; } = "";
        public string Sort { get; set; } = "";
        public string Summary { get; set; } = "";
        public List<string> Tags { get; set; } = new();
        public List<SubtitleTrack> Subtitles { get; set; } = new();
        public int? Ep { get; set; }
        public long Size { get; set; }
        public long Mtime { get; set; }
        public double Duration { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public string Vcodec { get; set; } = "";
        public string Acodec { get; set; } = "";
        public double Fps { get; set; }
        public long Bitrate { get; set; }
        public bool BrowserCompatible { get; set; } = true;
        public string? CodecWarning { get; set; }
        public string Poster { get; set; } = "";
        public string Sprite { get; set; } = "";
        public int SpriteFrames { get; set; }
        public int SpriteCols { get; set; }
        public int SpriteRows { get; set; }
        public bool Ok { get; set; } = true;
        public string Error { get; set; } = "";
    }

    private sealed class ManifestSourceItem
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Dir { get; set; } = "";
        public int Count { get; set; }
        public long TotalSize { get; set; }
    }

    public static async Task<ManifestBuildResult> BuildAsync(
        ManifestBuildOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var sw = Stopwatch.StartNew();

        string rootFull = Path.GetFullPath(options.LibraryRoot);
        string dataDirFull = Path.GetFullPath(options.DataDir);
        string thumbsDir = Path.Combine(dataDirFull, "thumbs");
        string spritesDir = Path.Combine(dataDirFull, "sprites");
        string manifestPath = Path.Combine(dataDirFull, "manifest.json");

        Directory.CreateDirectory(thumbsDir);
        Directory.CreateDirectory(spritesDir);

        string assetPrefix = ComputeAssetPrefix(rootFull, dataDirFull);
        var errors = new List<string>();
        var errorLock = new object();

        int spriteFrames = Math.Max(1, options.SpriteFrames);
        int spriteCols = Math.Max(1, options.SpriteCols);
        int spriteRows = (spriteFrames + spriteCols - 1) / spriteCols;

        string? ffprobePath = options.MediaProber is null
            ? FfmpegLocator.FindTool("ffprobe", options.FfmpegDir)
            : null;
        string? ffmpegPath = options.ThumbnailGenerator is null || options.SpriteGenerator is null
            ? FfmpegLocator.FindTool("ffmpeg", options.FfmpegDir)
            : null;

        var scanned = ScanVideos(rootFull, options, errors);
        var idAssignments = ContentFingerprint.AssignManifestIds(
            scanned.Select(v => (v.RelativePath, v.ContentKey)));
        var assignByRel = idAssignments.ToDictionary(a => a.RelativePath, StringComparer.Ordinal);

        var videoStemsByDir = new Dictionary<string, HashSet<string>>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var v in scanned)
        {
            string? dir = Path.GetDirectoryName(v.FullPath);
            if (string.IsNullOrEmpty(dir)) continue;
            if (!videoStemsByDir.TryGetValue(dir, out var stems))
            {
                stems = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                videoStemsByDir[dir] = stems;
            }
            string vStem = Path.GetFileNameWithoutExtension(v.FileName);
            if (!string.IsNullOrEmpty(vStem))
                stems.Add(vStem);
        }

        var prevCache = options.Incremental
            ? LoadPreviousManifestCache(manifestPath)
            : new Dictionary<string, CachedVideoEntry>(StringComparer.Ordinal);
        var summaries = LoadSummaries(options.SummariesFile);

        int reused = 0;
        int processed = 0;
        int failed = 0;
        int concurrency = Math.Clamp(options.Concurrency, 1, 16);

        var videoItems = new ManifestVideoItem[scanned.Count];
        using var gate = new SemaphoreSlim(concurrency, concurrency);

        var tasks = scanned.Select(async (item, index) =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                var assign = assignByRel[item.RelativePath];

                string posterFile = Path.Combine(thumbsDir, $"{assign.Id}.jpg");
                string spriteFile = Path.Combine(spritesDir, $"{assign.Id}.jpg");
                bool posterExists = File.Exists(posterFile) && new FileInfo(posterFile).Length > 0;
                bool spriteExists = File.Exists(spriteFile) && new FileInfo(spriteFile).Length > 0;

                MediaProbeInfo? probe = null;
                bool itemReused = false;
                string itemError = "";

                if (options.Incremental
                    && prevCache.TryGetValue(assign.Id, out var cached)
                    && cached.Ok
                    && cached.Size == item.Size
                    && cached.MtimeUnix == item.MtimeUnix)
                {
                    probe = new MediaProbeInfo(
                        cached.Duration,
                        cached.Width,
                        cached.Height,
                        cached.VCodec,
                        cached.ACodec,
                        cached.Fps,
                        cached.Bitrate);

                    if (posterExists && spriteExists)
                    {
                        itemReused = true;
                        Interlocked.Increment(ref reused);
                    }
                }

                if (!itemReused)
                {
                    if (probe is null)
                    {
                        probe = await ProbeMediaAsync(item.FullPath, ffprobePath, options, ct).ConfigureAwait(false);
                    }

                    bool okPoster = posterExists && options.Incremental;
                    if (!okPoster && probe is not null)
                    {
                        okPoster = await GenerateThumbnailAsync(item.FullPath, posterFile, probe, ffmpegPath, options, ct).ConfigureAwait(false);
                    }

                    bool okSprite = spriteExists && options.Incremental;
                    if (!okSprite && probe is not null)
                    {
                        okSprite = await GenerateSpriteAsync(item.FullPath, spriteFile, probe, ffmpegPath, options, spriteFrames, spriteCols, spriteRows, ct).ConfigureAwait(false);
                    }

                    posterExists = okPoster || (File.Exists(posterFile) && new FileInfo(posterFile).Length > 0);
                    spriteExists = okSprite || (File.Exists(spriteFile) && new FileInfo(spriteFile).Length > 0);

                    if (probe is null)
                    {
                        itemError = "Media probe failed.";
                        Interlocked.Increment(ref failed);
                        lock (errorLock) errors.Add($"{item.RelativePath}: {itemError}");
                    }
                    else
                    {
                        Interlocked.Increment(ref processed);
                    }
                }

                string vcodec = probe?.VCodec ?? "";
                var (browserCompat, codecWarning) = EvaluateBrowserCompatibility(vcodec);

                SummaryEntry? summaryEntry = null;
                if (!summaries.TryGetValue(assign.ContentKey, out summaryEntry))
                    summaries.TryGetValue(assign.Id, out summaryEntry);

                string stem = Path.GetFileNameWithoutExtension(item.FileName);
                string title = !string.IsNullOrWhiteSpace(summaryEntry?.Title)
                    ? summaryEntry!.Title!.Trim()
                    : (!string.IsNullOrWhiteSpace(stem) ? stem : item.FileName);
                string? itemDir = Path.GetDirectoryName(item.FullPath);
                IReadOnlySet<string>? siblingStems = itemDir is not null && videoStemsByDir.TryGetValue(itemDir, out var ss) ? ss : null;
                var subtitles = DiscoverSubtitles(item.FullPath, item.RelativePath, siblingStems);

                videoItems[index] = new ManifestVideoItem
                {
                    Id = assign.Id,
                    ContentKey = assign.ContentKey,
                    IsDuplicate = assign.IsDuplicate,
                    Src = item.SourceId,
                    SrcName = item.SourceId,
                    Rel = item.RelativePath,
                    File = item.FileName,
                    Title = title,
                    Sort = stem,
                    Summary = summaryEntry?.Summary ?? "",
                    Tags = summaryEntry?.Tags is { Count: > 0 } ? new List<string>(summaryEntry.Tags) : new List<string>(),
                    Subtitles = subtitles,
                    Ep = TryExtractEpisode(stem),
                    Size = item.Size,
                    Mtime = item.MtimeUnix,
                    Duration = probe?.Duration ?? 0,
                    Width = probe?.Width ?? 0,
                    Height = probe?.Height ?? 0,
                    Vcodec = vcodec,
                    Acodec = probe?.ACodec ?? "",
                    Fps = probe?.Fps ?? 0,
                    Bitrate = probe?.Bitrate ?? 0,
                    BrowserCompatible = browserCompat,
                    CodecWarning = codecWarning,
                    Poster = posterExists ? $"{assetPrefix}/thumbs/{assign.Id}.jpg" : "",
                    Sprite = spriteExists ? $"{assetPrefix}/sprites/{assign.Id}.jpg" : "",
                    SpriteFrames = spriteExists ? spriteFrames : 0,
                    SpriteCols = spriteExists ? spriteCols : 0,
                    SpriteRows = spriteExists ? spriteRows : 0,
                    Ok = probe is not null,
                    Error = itemError,
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var assign = assignByRel[item.RelativePath];
                Interlocked.Increment(ref failed);
                lock (errorLock) errors.Add($"{item.RelativePath}: {ex.Message}");

                string stem = Path.GetFileNameWithoutExtension(item.FileName);
                videoItems[index] = new ManifestVideoItem
                {
                    Id = assign.Id,
                    ContentKey = assign.ContentKey,
                    IsDuplicate = assign.IsDuplicate,
                    Src = item.SourceId,
                    SrcName = item.SourceId,
                    Rel = item.RelativePath,
                    File = item.FileName,
                    Title = stem,
                    Sort = stem,
                    Ep = TryExtractEpisode(stem),
                    Size = item.Size,
                    Mtime = item.MtimeUnix,
                    BrowserCompatible = true,
                    Ok = false,
                    Error = ex.Message,
                };
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var sortedVideos = videoItems
            .OrderBy(v => v.Src, StringComparer.Ordinal)
            .ThenBy(v => v.Rel, StringComparer.Ordinal)
            .ToList();

        var sources = sortedVideos
            .GroupBy(v => v.Src, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new ManifestSourceItem
            {
                Id = g.Key,
                Name = g.Key,
                Dir = g.Key,
                Count = g.Count(),
                TotalSize = g.Sum(v => v.Size),
            })
            .ToList();

        int prunedImages = 0;
        if (options.PruneStaleAssets)
        {
            var keepIds = new HashSet<string>(sortedVideos.Select(v => v.Id), StringComparer.OrdinalIgnoreCase);
            prunedImages += PruneDirectory(thumbsDir, keepIds);
            prunedImages += PruneDirectory(spritesDir, keepIds);
        }

        var manifest = new
        {
            version = 1,
            libraryName = options.LibraryName,
            librarySubtitle = options.LibrarySubtitle,
            generatedAt = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            sources,
            sprite = new
            {
                frames = spriteFrames,
                cols = spriteCols,
                rows = spriteRows,
                width = options.SpriteWidth,
                height = options.SpriteHeight,
            },
            videos = sortedVideos,
        };

        AtomicFile.WriteJson(manifestPath, manifest);
        sw.Stop();

        return new ManifestBuildResult
        {
            TotalVideos = sortedVideos.Count,
            Reused = reused,
            Processed = processed,
            Failed = failed,
            PrunedImages = prunedImages,
            SourcesCount = sources.Count,
            ManifestPath = manifestPath,
            Errors = errors,
            ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 3),
        };
    }

    /// <summary>
    /// Discovers sibling <c>.vtt</c> and <c>.srt</c> subtitle files matching
    /// <c>&lt;stem&gt;.vtt</c>, <c>&lt;stem&gt;.srt</c>, <c>&lt;stem&gt;.&lt;lang&gt;.vtt</c>, or <c>&lt;stem&gt;.&lt;lang&gt;.srt</c>.
    /// URLs are segment-escaped under <c>/media/...</c>.
    /// </summary>
    public static List<SubtitleTrack> DiscoverSubtitles(
        string videoFullPath,
        string videoRelativePath,
        IReadOnlySet<string>? siblingVideoStems = null)
    {
        var tracks = new List<SubtitleTrack>();
        if (string.IsNullOrWhiteSpace(videoFullPath)) return tracks;

        string? dir = Path.GetDirectoryName(videoFullPath);
        string stem = Path.GetFileNameWithoutExtension(videoFullPath);
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(stem) || !Directory.Exists(dir))
            return tracks;

        string normRel = ContentFingerprint.NormalizeRelativePath(videoRelativePath);
        int lastSlash = normRel.LastIndexOf('/');
        string folderRel = lastSlash >= 0 ? normRel[..lastSlash] : "";
        StringComparison cmp = GetPathComparison();

        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(dir); }
        catch { return tracks; }

        string prefix = stem + ".";
        foreach (string file in files)
        {
            string name = Path.GetFileName(file);
            if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;

            string ext = Path.GetExtension(name);
            string format;
            if (ext.Equals(".vtt", StringComparison.OrdinalIgnoreCase)) format = "vtt";
            else if (ext.Equals(".srt", StringComparison.OrdinalIgnoreCase)) format = "srt";
            else continue;

            string subStem = Path.GetFileNameWithoutExtension(name);
            string lang;
            string label;

            if (string.Equals(subStem, stem, cmp))
            {
                lang = "und";
                label = "Default";
            }
            else if (subStem.StartsWith(prefix, cmp))
            {
                if (siblingVideoStems is not null && siblingVideoStems.Contains(subStem))
                    continue;
                string rawLang = subStem[prefix.Length..].Trim();
                if (string.IsNullOrEmpty(rawLang) || !IsValidSubtitleLang(rawLang))
                    continue;
                lang = rawLang;
                label = FormatSubtitleLabel(rawLang);
            }
            else
            {
                continue;
            }

            string subRel = string.IsNullOrEmpty(folderRel) ? name : $"{folderRel}/{name}";
            string url = "/media/" + string.Join(
                '/',
                subRel.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
            tracks.Add(new SubtitleTrack(lang, label, url, format));
        }

        tracks.Sort((a, b) =>
        {
            int aDef = string.Equals(a.Lang, "und", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            int bDef = string.Equals(b.Lang, "und", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            int c = aDef.CompareTo(bDef);
            if (c != 0) return c;
            c = string.Compare(a.Lang, b.Lang, StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
            int aFmt = string.Equals(a.Format, "vtt", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            int bFmt = string.Equals(b.Format, "vtt", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            c = aFmt.CompareTo(bFmt);
            if (c != 0) return c;
            return string.CompareOrdinal(a.Url, b.Url);
        });

        return tracks;
    }

    private static bool IsValidSubtitleLang(string rawLang)
    {
        try
        {
            return SubtitleLangRegex.IsMatch(rawLang);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static string FormatSubtitleLabel(string rawLang)
        => SubtitleLanguageLabels.TryGetValue(rawLang, out string? friendly) ? friendly : rawLang;

    /// <summary>Evaluates whether a video codec is broadly compatible with HTML5 browsers.</summary>
    public static (bool Compatible, string? Warning) EvaluateBrowserCompatibility(string? vcodec)
    {
        string codec = (vcodec ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(codec))
            return (true, null);

        if (IncompatibleCodecs.Contains(codec)
            || codec.StartsWith("wmv", StringComparison.Ordinal)
            || codec.StartsWith("vp6", StringComparison.Ordinal)
            || codec.Contains("hevc", StringComparison.Ordinal)
            || codec.Contains("h265", StringComparison.Ordinal))
        {
            return (false, $"Video codec '{codec}' may not play natively in all browsers; consider transcoding or remuxing to H.264.");
        }

        return (true, null);
    }

    private static async Task<MediaProbeInfo?> ProbeMediaAsync(
        string videoPath,
        string? ffprobePath,
        ManifestBuildOptions options,
        CancellationToken ct)
    {
        if (options.MediaProber is not null)
            return await options.MediaProber(videoPath, ct).ConfigureAwait(false);

        if (string.IsNullOrEmpty(ffprobePath))
            return null;

        try
        {
            var args = new[]
            {
                "-v", "error",
                "-show_entries", "format=duration,bit_rate:stream=codec_type,codec_name,width,height,r_frame_rate,avg_frame_rate,bit_rate",
                "-of", "json",
                videoPath,
            };
            var timeout = TimeSpan.FromSeconds(Math.Clamp(options.ProbeTimeoutSeconds, 5, 300));
            var res = await ProcessProbe.RunCaptureAsync(ffprobePath, args, timeout, ct).ConfigureAwait(false);
            if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StdOut))
                return null;

            using var doc = JsonDocument.Parse(res.StdOut);
            var root = doc.RootElement;

            double duration = 0;
            long bitrate = 0;
            if (TryGetPropertyIgnoreCase(root, "format", out var fmt))
            {
                duration = TryGetDouble(fmt, "duration");
                bitrate = TryGetInt64(fmt, "bit_rate");
            }

            int width = 0;
            int height = 0;
            string vcodec = "";
            string acodec = "";
            double fps = 0;

            if (TryGetPropertyIgnoreCase(root, "streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in streams.EnumerateArray())
                {
                    string? codecType = TryGetString(s, "codec_type");
                    if (string.Equals(codecType, "video", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(vcodec))
                    {
                        vcodec = TryGetString(s, "codec_name") ?? "";
                        width = (int)TryGetInt64(s, "width");
                        height = (int)TryGetInt64(s, "height");
                        fps = ParseFrameRate(TryGetString(s, "avg_frame_rate"))
                              ?? ParseFrameRate(TryGetString(s, "r_frame_rate"))
                              ?? 0;
                        if (bitrate <= 0)
                            bitrate = TryGetInt64(s, "bit_rate");
                    }
                    else if (string.Equals(codecType, "audio", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(acodec))
                    {
                        acodec = TryGetString(s, "codec_name") ?? "";
                    }
                }
            }

            return new MediaProbeInfo(
                Math.Round(duration, 3),
                width,
                height,
                vcodec,
                acodec,
                Math.Round(fps, 3),
                bitrate);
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

    private static async Task<bool> GenerateThumbnailAsync(
        string videoPath,
        string outputPath,
        MediaProbeInfo probe,
        string? ffmpegPath,
        ManifestBuildOptions options,
        CancellationToken ct)
    {
        if (options.ThumbnailGenerator is not null)
            return await options.ThumbnailGenerator(videoPath, outputPath, probe, options, ct).ConfigureAwait(false);

        if (string.IsNullOrEmpty(ffmpegPath))
            return false;

        int tw = Math.Max(64, options.ThumbnailWidth);
        int th = Math.Max(36, options.ThumbnailHeight);
        string scaleFilter = $"scale={tw}:{th}:force_original_aspect_ratio=decrease";
        var timeout = TimeSpan.FromSeconds(Math.Clamp(options.FfmpegTimeoutSeconds, 10, 600));

        // 12% -> 50% -> 0% fallback.
        double dur = Math.Max(0, probe.Duration);
        double[] candidates = dur > 0
            ? new[] { dur * 0.12, dur * 0.50, 0.0 }
            : new[] { 0.0 };

        foreach (double ts in candidates.Distinct())
        {
            var args = new[]
            {
                "-v", "error",
                "-y",
                "-ss", ts.ToString("F3", CultureInfo.InvariantCulture),
                "-i", videoPath,
                "-frames:v", "1",
                "-vf", scaleFilter,
                "-q:v", "4",
                outputPath,
            };
            var res = await ProcessProbe.RunCaptureAsync(ffmpegPath, args, timeout, ct).ConfigureAwait(false);
            if (res.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
                return true;
        }

        return false;
    }

    private static async Task<bool> GenerateSpriteAsync(
        string videoPath,
        string outputPath,
        MediaProbeInfo probe,
        string? ffmpegPath,
        ManifestBuildOptions options,
        int frames,
        int cols,
        int rows,
        CancellationToken ct)
    {
        if (options.SpriteGenerator is not null)
            return await options.SpriteGenerator(videoPath, outputPath, probe, options, ct).ConfigureAwait(false);

        if (string.IsNullOrEmpty(ffmpegPath))
            return false;

        int sw = Math.Max(32, options.SpriteWidth);
        int sh = Math.Max(18, options.SpriteHeight);
        double dur = Math.Max(1.0, probe.Duration);
        double fps = frames / dur;
        var timeout = TimeSpan.FromSeconds(Math.Clamp(options.FfmpegTimeoutSeconds, 15, 600));

        // Fast single-pass sprite tiling.
        string vf = string.Create(
            CultureInfo.InvariantCulture,
            $"fps={fps:F6},scale={sw}:{sh}:force_original_aspect_ratio=decrease,pad={sw}:{sh}:(ow-iw)/2:(oh-ih)/2,tile={cols}x{rows}");
        var args = new[]
        {
            "-v", "error",
            "-y",
            "-i", videoPath,
            "-vf", vf,
            "-frames:v", "1",
            "-q:v", "5",
            outputPath,
        };
        var res = await ProcessProbe.RunCaptureAsync(ffmpegPath, args, timeout, ct).ConfigureAwait(false);
        if (res.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
            return true;

        // Graceful fallback: seek individual frames into a temp dir and tile them.
        string tempDir = Path.Combine(Path.GetTempPath(), "nwzl-sprite-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            int extracted = 0;
            for (int i = 0; i < frames; i++)
            {
                ct.ThrowIfCancellationRequested();
                double ts = dur <= 1.0 ? 0 : (dur * (i + 0.5)) / frames;
                string frameOut = Path.Combine(tempDir, $"f_{extracted:D3}.jpg");
                var fArgs = new[]
                {
                    "-v", "error",
                    "-y",
                    "-ss", ts.ToString("F3", CultureInfo.InvariantCulture),
                    "-i", videoPath,
                    "-frames:v", "1",
                    "-vf", $"scale={sw}:{sh}:force_original_aspect_ratio=decrease,pad={sw}:{sh}:(ow-iw)/2:(oh-ih)/2",
                    "-q:v", "5",
                    frameOut,
                };
                var fRes = await ProcessProbe.RunCaptureAsync(ffmpegPath, fArgs, TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
                if (fRes.ExitCode == 0 && File.Exists(frameOut) && new FileInfo(frameOut).Length > 0)
                    extracted++;
            }

            if (extracted == 0) return false;

            string pattern = Path.Combine(tempDir, "f_%03d.jpg");
            var tileArgs = new[]
            {
                "-v", "error",
                "-y",
                "-framerate", "1",
                "-i", pattern,
                "-vf", $"tile={cols}x{rows}",
                "-frames:v", "1",
                "-q:v", "5",
                outputPath,
            };
            var tRes = await ProcessProbe.RunCaptureAsync(ffmpegPath, tileArgs, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            return tRes.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0;
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private static List<ScannedVideo> ScanVideos(string rootFull, ManifestBuildOptions options, List<string> errors)
    {
        var result = new List<ScannedVideo>();
        if (!Directory.Exists(rootFull)) return result;

        var skipSet = new HashSet<string>(options.SkipDirs ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        var extSet = new HashSet<string>(
            (options.AllowedExtensions ?? new List<string>()).Select(e => e.StartsWith('.') ? e : "." + e),
            StringComparer.OrdinalIgnoreCase);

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
                if (!extSet.Contains(Path.GetExtension(name))) continue;

                try
                {
                    var (key, size, mtime) = options.FingerprintProvider is not null
                        ? options.FingerprintProvider(file)
                        : ContentFingerprint.ComputeContentKey(file);

                    string rel = ContentFingerprint.NormalizeRelativePath(Path.GetRelativePath(rootFull, file));
                    int slash = rel.IndexOf('/');
                    string sourceId = slash > 0 ? rel[..slash] : "root";
                    result.Add(new ScannedVideo(file, rel, sourceId, name, key, size, mtime));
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

    private static Dictionary<string, CachedVideoEntry> LoadPreviousManifestCache(string manifestPath)
    {
        var map = new Dictionary<string, CachedVideoEntry>(StringComparer.Ordinal);
        if (!File.Exists(manifestPath)) return map;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            if (!TryGetPropertyIgnoreCase(doc.RootElement, "videos", out var videos) || videos.ValueKind != JsonValueKind.Array)
                return map;

            foreach (var v in videos.EnumerateArray())
            {
                if (v.ValueKind != JsonValueKind.Object) continue;
                string? id = TryGetString(v, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;

                map[id] = new CachedVideoEntry(
                    id,
                    TryGetInt64(v, "size"),
                    TryGetInt64(v, "mtime"),
                    TryGetDouble(v, "duration"),
                    (int)TryGetInt64(v, "width"),
                    (int)TryGetInt64(v, "height"),
                    TryGetString(v, "vcodec") ?? "",
                    TryGetString(v, "acodec") ?? "",
                    TryGetDouble(v, "fps"),
                    TryGetInt64(v, "bitrate"),
                    !string.IsNullOrEmpty(TryGetString(v, "poster")),
                    !string.IsNullOrEmpty(TryGetString(v, "sprite")),
                    TryGetBool(v, "ok", defaultValue: true),
                    TryGetString(v, "error") ?? "");
            }
        }
        catch
        {
            // Ignore corrupt prior manifest.
        }

        return map;
    }

    private static Dictionary<string, SummaryEntry> LoadSummaries(string summariesPath)
    {
        var map = new Dictionary<string, SummaryEntry>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(summariesPath) || !File.Exists(summariesPath))
            return map;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(summariesPath));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return map;

            if (TryGetPropertyIgnoreCase(root, "summaries", out var nested) && nested.ValueKind == JsonValueKind.Object)
                ReadSummariesObject(nested, map);
            else if (TryGetPropertyIgnoreCase(root, "items", out var items) && items.ValueKind == JsonValueKind.Object)
                ReadSummariesObject(items, map);
            else
                ReadSummariesObject(root, map);
        }
        catch
        {
            // Ignore unreadable or corrupt summaries.json.
        }

        return map;
    }

    private static void ReadSummariesObject(JsonElement obj, Dictionary<string, SummaryEntry> map)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                map[prop.Name] = new SummaryEntry(null, prop.Value.GetString(), null);
            }
            else if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                List<string>? tags = TryGetStringList(prop.Value, "tags");
                map[prop.Name] = new SummaryEntry(
                    TryGetString(prop.Value, "title"),
                    TryGetString(prop.Value, "summary"),
                    tags);
            }
        }
    }

    private static List<string>? TryGetStringList(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var el) || el.ValueKind != JsonValueKind.Array)
            return null;
        var raw = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                raw.Add(s);
        }
        return TitlePipeline.NormalizeTags(raw, 32);
    }

    private static int PruneDirectory(string dir, HashSet<string> keepIds)
    {
        if (!Directory.Exists(dir)) return 0;
        int pruned = 0;
        foreach (string file in Directory.EnumerateFiles(dir, "*.jpg", SearchOption.TopDirectoryOnly))
        {
            string id = Path.GetFileNameWithoutExtension(file);
            if (!keepIds.Contains(id))
            {
                try
                {
                    File.Delete(file);
                    pruned++;
                }
                catch
                {
                    // Ignore locked stale asset.
                }
            }
        }
        return pruned;
    }

    private static string ComputeAssetPrefix(string rootFull, string dataDirFull)
    {
        string trimmedRoot = rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string trimmedData = dataDirFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmedData.StartsWith(trimmedRoot + Path.DirectorySeparatorChar, GetPathComparison())
            || trimmedData.StartsWith(trimmedRoot + Path.AltDirectorySeparatorChar, GetPathComparison()))
        {
            return ContentFingerprint.NormalizeRelativePath(Path.GetRelativePath(trimmedRoot, trimmedData)).TrimEnd('/');
        }
        string leaf = Path.GetFileName(trimmedData);
        return string.IsNullOrWhiteSpace(leaf) ? "data" : leaf;
    }

    private static int? TryExtractEpisode(string stem)
    {
        try
        {
            var m = LeadingEpisodeRegex.Match(stem);
            if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ep))
                return ep;
        }
        catch (RegexMatchTimeoutException)
        {
        }
        return null;
    }

    private static double? ParseFrameRate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        int slash = s.IndexOf('/');
        if (slash > 0 && slash < s.Length - 1)
        {
            if (double.TryParse(s[..slash], NumberStyles.Float, CultureInfo.InvariantCulture, out double num)
                && double.TryParse(s[(slash + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double den)
                && den > 0)
            {
                double val = num / den;
                return double.IsFinite(val) && val > 0 ? val : null;
            }
            return null;
        }
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double direct) && direct > 0
            ? direct
            : null;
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

    private static bool TryGetBool(JsonElement obj, string name, bool defaultValue)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var prop)) return defaultValue;
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => defaultValue,
        };
    }

    private static string? TryGetString(JsonElement obj, string name)
        => TryGetPropertyIgnoreCase(obj, name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static long TryGetInt64(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var el)) return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v)) return v;
        if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long sv)) return sv;
        return 0;
    }

    private static double TryGetDouble(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var el)) return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double v)) return v;
        if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sv)) return sv;
        return 0;
    }

    private static StringComparison GetPathComparison()
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
