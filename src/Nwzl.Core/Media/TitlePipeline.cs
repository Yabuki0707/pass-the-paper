using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Nwzl.Core.Common;
using Nwzl.Core.Config;

namespace Nwzl.Core.Media;

/// <summary>Discovered video item processed by <see cref="TitlePipeline"/>.</summary>
public sealed record TitleVideoItem(
    string FullPath,
    string RelativePath,
    string Folder,
    string FileName,
    string ContentKey,
    long Size,
    long MtimeUnix,
    string? Hint);

/// <summary>Structured progress event emitted by <see cref="TitlePipeline"/> (never contains secrets).</summary>
public sealed record TitleProgressEvent(
    string Type,
    string Timestamp,
    string? ContentKey = null,
    string? File = null,
    string? Title = null,
    string? Message = null,
    int? Attempt = null,
    int? Done = null,
    int? Total = null)
{
    private static readonly JsonSerializerOptions CompactJsonOpts = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string ToJsonLine() => JsonSerializer.Serialize(this, CompactJsonOpts);
}

/// <summary>Proposed rename entry returned in <see cref="TitlePipelineResult.DryRunItems"/>.</summary>
public sealed record TitleDryRunItem(
    string ContentKey,
    string OldRelativePath,
    string ProposedRelativePath,
    string Title,
    string? Summary,
    bool FromCache,
    bool IsDuplicateSibling,
    List<string>? Tags = null);

/// <summary>Execution options for <see cref="TitlePipeline"/>.</summary>
public sealed class TitlePipelineOptions
{
    public TitlePipelineConfig Config { get; set; } = new();
    public string LibraryRoot { get; set; } = "";
    public string StateDir { get; set; } = "";
    public string RenameLogFile { get; set; } = "";
    public string SummariesFile { get; set; } = "";
    public string? FfmpegDir { get; set; }
    public bool DryRun { get; set; }
    public bool ApplyOnly { get; set; }
    public bool Force { get; set; }
    public string? OnlyFilter { get; set; }
    public int? Limit { get; set; }
    public int? Concurrency { get; set; }
    public string DuplicateSuffix { get; set; } = "(dup)";
    public TimeSpan BaseRetryDelay { get; set; } = TimeSpan.FromSeconds(2);
    public Action<TitleProgressEvent>? OnProgress { get; set; }

    /// <summary>Optional caller-owned HttpClient for Vision LLM calls (not disposed by the pipeline).</summary>
    public HttpClient? HttpClient { get; set; }

    /// <summary>Optional delay hook for deterministic retry backoff unit tests.</summary>
    public Func<TimeSpan, CancellationToken, Task>? DelayAsync { get; set; }

    /// <summary>Optional test seam replacing ffmpeg keyframe extraction and contact sheet creation.</summary>
    public Func<TitleVideoItem, TitlePipelineConfig, CancellationToken, Task<IReadOnlyList<byte[]>>>? ContactSheetBuilder { get; set; }

    public static TitlePipelineOptions FromConfig(NwzlConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        return new TitlePipelineOptions
        {
            Config = cfg.TitlePipeline,
            LibraryRoot = cfg.ResolveLibraryRoot(),
            StateDir = cfg.Resolve(cfg.TitlePipeline.StateDir),
            RenameLogFile = cfg.Resolve(cfg.TitlePipeline.RenameLogFile),
            SummariesFile = cfg.Resolve(cfg.TitlePipeline.SummariesFile),
            FfmpegDir = string.IsNullOrWhiteSpace(cfg.FfmpegDir) ? null : cfg.Resolve(cfg.FfmpegDir),
        };
    }
}

/// <summary>Structured summary returned by <see cref="TitlePipeline.RunAsync"/>.</summary>
public sealed class TitlePipelineResult
{
    public int Scanned { get; init; }
    public int Cached { get; init; }
    public int Todo { get; init; }
    public int Pending { get; init; }
    public int Succeeded { get; init; }
    public int Failed { get; init; }
    public int Renamed { get; init; }
    public int Skipped { get; init; }
    public bool AuthFailed { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
    public IReadOnlyList<TitleDryRunItem> DryRunItems { get; init; } = Array.Empty<TitleDryRunItem>();
    public string SummariesPath { get; init; } = "";
}

/// <summary>Execution options for <see cref="TitlePipeline.UndoAsync"/>.</summary>
public sealed class TitleUndoOptions
{
    public string LibraryRoot { get; set; } = "";
    public string RenameLogFile { get; set; } = "";
    public string? BatchId { get; set; }
    public int? LastCount { get; set; }
    public bool All { get; set; } = false;
    public bool DryRun { get; set; } = true;
    public bool Apply { get; set; } = false;

    public static TitleUndoOptions FromConfig(NwzlConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        return new TitleUndoOptions
        {
            LibraryRoot = cfg.ResolveLibraryRoot(),
            RenameLogFile = cfg.Resolve(cfg.TitlePipeline.RenameLogFile),
        };
    }
}

/// <summary>Per-entry outcome returned by <see cref="TitlePipeline.UndoAsync"/>.</summary>
public sealed record TitleUndoEntryResult(
    string Old,
    string New,
    string? BatchId,
    string Status,
    string? Error = null);

/// <summary>Structured summary returned by <see cref="TitlePipeline.UndoAsync"/>.</summary>
public sealed class TitleUndoResult
{
    public bool DryRun { get; init; }
    public string LogPath { get; init; } = "";
    public string? SelectedBatchId { get; init; }
    public int TotalCandidates { get; init; }
    public int RevertedCount { get; init; }
    public int SkippedCount { get; init; }
    public int FailedCount { get; init; }
    public IReadOnlyList<TitleUndoEntryResult> Items { get; init; } = Array.Empty<TitleUndoEntryResult>();
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

/// <summary>Parsed Vision LLM response payload.</summary>
public sealed record ParsedTitleResponse(
    string Title,
    string Summary,
    IReadOnlyList<string> Evidence,
    List<string>? Tags = null);

/// <summary>Thrown on HTTP 401/403 so the batch aborts cleanly without burning quota.</summary>
public sealed class TitleAuthException : Exception
{
    public int StatusCode { get; }

    public TitleAuthException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}

/// <summary>
/// Cross-platform pure-C# video title pipeline:
/// scans library subdirectories, builds motion-weighted contact sheets via ffmpeg/ffprobe,
/// calls an OpenAI-compatible Vision LLM with retries &amp; auth-abort protection,
/// caches per content key atomically, renames safely, and maintains summaries.json + rename-log.json.
/// </summary>
public static class TitlePipeline
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);
    private static readonly Regex WhitespaceCollapse = new(@"\s+", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex PrefixTokenRegex = new(
        @"\{([a-zA-Z0-9_]+)(?::([^{}]+))?\}",
        RegexOptions.CultureInvariant,
        RegexTimeout);
    private static readonly Regex PythonIntFormatRegex = new(
        @"^(?:0)?(\d+)[dD]$",
        RegexOptions.CultureInvariant,
        RegexTimeout);
    private static readonly Regex BuiltInSeriesPrefixRegex = new(
        @"^(?:(?:第\s*\d+\s*[期集话回章](?:\s*(?:预告|先导片?|花絮|番外|特别篇|加更|纯享|SP))?)|(?:(?:番外|特别篇|加更|纯享|预告|先导片?|花絮)(?:\s*第?\s*\d+\s*[期集话回章]?)?)|(?:S\d{1,2}E\d{1,3}(?:\s*(?:SP|OVA|Preview))?)|(?:(?:EP|SP)\s*\d{1,3}))(?=$|[\s_\-·:：、\[\]（）()【】])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);
    private static readonly double[] FallbackOffsetsSeconds = { -1.5, 1.5, -3.0 };
    private static readonly int[] RetryStatusCodes = { 429, 500, 502, 503, 504 };
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".webm", ".mkv", ".mov", ".avi", ".flv", ".ts", ".wmv", ".mpg", ".mpeg", ".3gp",
    };

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly JsonSerializerOptions CompactDeserializeOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Neutral default naming rules evaluated in order (ISO date before numeric prefix).</summary>
    public static IReadOnlyList<NamingRuleConfig> DefaultNamingRules { get; } = new[]
    {
        new NamingRuleConfig
        {
            Name = "iso_date",
            Pattern = @"^(\d{4})[-_](\d{1,2})[-_](\d{1,2})",
            Kind = "date",
            MonthGroup = 2,
            DayGroup = 3,
        },
        new NamingRuleConfig
        {
            Name = "numeric_id",
            Pattern = @"^(\d+)$",
            Kind = "ep",
            EpisodeGroup = 1,
        },
        new NamingRuleConfig
        {
            Name = "numeric_prefix",
            Pattern = @"^(\d+)[_\-](.+)$",
            Kind = "ep",
            EpisodeGroup = 1,
        },
    };

    public const string DefaultSystemPrompt =
        "You organize video archives such as documentaries, tech talks, tutorials, lectures, and field recordings. " +
        "Inspect the provided contact sheet frames and optional filename hints, then respond strictly with a single JSON object " +
        "containing exactly these keys: " +
        "\"title\" (concise, factual, descriptive title suitable as a filename without extension), " +
        "\"summary\" (brief one-to-two sentence description of what the video covers), and " +
        "\"evidence\" (array of up to 6 short visual or on-screen text observations). " +
        "Do not wrap the JSON in extra commentary. Avoid guessing details that are not visible in the frames.";

    public const string DefaultUserPromptTemplate =
        "Folder: {folder}\n" +
        "Original file: {fileName}\n" +
        "Naming hint: {hint}\n" +
        "Max title length: {maxTitleLength} characters\n" +
        "Max summary length: {maxSummaryLength} characters\n" +
        "Style examples:\n{examples}\n\n" +
        "Return strict JSON with keys: title, summary, evidence.";

    public static IReadOnlyList<string> DefaultExampleTitles { get; } = new[]
    {
        "Distributed Systems Lecture - Consensus Algorithms",
        "Coastal Documentary - Morning Tide Over Harbor",
        "Workshop Tutorial - Soldering Surface-Mount Boards",
    };

    private sealed class TitleStateRecord
    {
        public string ContentKey { get; set; } = "";
        public string Status { get; set; } = "error";
        public string? Title { get; set; }
        public string? Summary { get; set; }
        public List<string> Evidence { get; set; } = new();
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Tags { get; set; }
        public int PromptVersion { get; set; }
        public string? Model { get; set; }
        public string? OriginalName { get; set; }
        public string? Folder { get; set; }
        public long Size { get; set; }
        public long MtimeUnix { get; set; }
        public string? Error { get; set; }
        public string UpdatedAt { get; set; } = "";
    }

    private sealed class RenameLogDocument
    {
        public List<RenameLogEntry> Entries { get; set; } = new();
    }

    private sealed class RenameLogEntry
    {
        public string Old { get; set; } = "";
        public string New { get; set; } = "";
        public string ContentKey { get; set; } = "";
        public string Title { get; set; } = "";
        public string RenamedAt { get; set; } = "";
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? BatchId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? RevertedAt { get; set; }
    }

    private sealed class SummaryRecord
    {
        public string ContentKey { get; set; } = "";
        public string Title { get; set; } = "";
        public string Summary { get; set; } = "";
        public List<string> Evidence { get; set; } = new();
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Tags { get; set; }
        public string? Model { get; set; }
        public int PromptVersion { get; set; }
        public string UpdatedAt { get; set; } = "";
    }

    private sealed record CompiledNamingRule(NamingRuleConfig Config, Regex Regex);

    public static async Task<TitlePipelineResult> RunAsync(
        TitlePipelineOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var cfg = options.Config ?? new TitlePipelineConfig();
        int maxTitleLen = Math.Max(8, cfg.MaxTitleLength);
        int maxSummaryLen = Math.Max(16, cfg.MaxSummaryLength);
        int concurrency = Math.Clamp(options.Concurrency ?? cfg.Concurrency, 1, 16);

        var errors = new List<string>();
        var dryRunItems = new List<TitleDryRunItem>();
        var errorLock = new object();

        var rules = CompileNamingRules(cfg.NamingRules, errors);
        var scanned = ScanVideos(options.LibraryRoot, cfg.SkipDirs, rules, errors);

        Emit(options, new TitleProgressEvent(
            "scan",
            UtcNowIso(),
            Message: $"Scanned {scanned.Count} video file(s).",
            Total: scanned.Count));

        // Optional substring filter.
        List<TitleVideoItem> candidates = scanned;
        if (!string.IsNullOrWhiteSpace(options.OnlyFilter))
        {
            string filter = options.OnlyFilter.Trim();
            candidates = scanned
                .Where(v => v.RelativePath.Contains(filter, StringComparison.OrdinalIgnoreCase)
                            || v.FileName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                            || v.ContentKey.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        // Partition into cached (ok) vs todo.
        var cachedByKey = new Dictionary<string, TitleStateRecord>(StringComparer.Ordinal);
        var todoUnique = new List<TitleVideoItem>();
        var seenTodoKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenCachedKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in candidates)
        {
            if (!options.Force && TryLoadValidCachedRecord(options.StateDir, item.ContentKey, cfg.PromptVersion, options.ApplyOnly, out var rec))
            {
                cachedByKey[item.ContentKey] = rec;
                seenCachedKeys.Add(item.ContentKey);
            }
            else if (seenTodoKeys.Add(item.ContentKey))
            {
                todoUnique.Add(item);
            }
        }

        int cachedCount = seenCachedKeys.Count;
        int pendingUniqueCount = todoUnique.Count;
        int todoCount = options.ApplyOnly ? 0 : pendingUniqueCount;

        if (!options.ApplyOnly && options.Limit is > 0 && todoUnique.Count > options.Limit.Value)
            todoUnique = todoUnique.Take(options.Limit.Value).ToList();

        int succeeded = 0;
        int failed = 0;
        bool authFailed = false;

        var newlyResolved = new Dictionary<string, TitleStateRecord>(StringComparer.Ordinal);
        var stateLock = new object();

        if (!options.ApplyOnly && todoUnique.Count > 0)
        {
            string? ffmpegPath = null;
            string? ffprobePath = null;
            if (options.ContactSheetBuilder is null)
            {
                ffmpegPath = FfmpegLocator.FindTool("ffmpeg", options.FfmpegDir);
                ffprobePath = FfmpegLocator.FindTool("ffprobe", options.FfmpegDir);
            }

            int maxTags = cfg.EnableTags ? Math.Clamp(cfg.MaxTags, 1, 32) : 0;
            string systemPrompt = ResolveSystemPrompt(cfg);
            if (maxTags > 0)
            {
                systemPrompt +=
                    $" Also include a \"tags\" key in the JSON object containing an array of up to {maxTags} concise multi-dimensional descriptive tags (e.g., topic, setting, format, mood), without '#' prefixes.";
            }
            string userTemplate = ResolveUserPromptTemplate(cfg);
            var examples = ResolveExampleTitles(cfg);
            var delayAsync = options.DelayAsync ?? Task.Delay;

            bool ownsClient = options.HttpClient is null;
            HttpClient httpClient = options.HttpClient ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var authCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            try
            {
                using var gate = new SemaphoreSlim(concurrency, concurrency);
                int doneCounter = 0;
                int totalTodo = todoUnique.Count;

                var tasks = todoUnique.Select(async video =>
                {
                    bool entered = false;
                    try
                    {
                        await gate.WaitAsync(authCts.Token).ConfigureAwait(false);
                        entered = true;
                        authCts.Token.ThrowIfCancellationRequested();

                        Emit(options, new TitleProgressEvent(
                            "start",
                            UtcNowIso(),
                            ContentKey: video.ContentKey,
                            File: video.RelativePath,
                            Done: Volatile.Read(ref doneCounter),
                            Total: totalTodo));

                        IReadOnlyList<byte[]> sheets;
                        if (options.ContactSheetBuilder is not null)
                        {
                            sheets = await options.ContactSheetBuilder(video, cfg, authCts.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            if (string.IsNullOrEmpty(ffmpegPath) || string.IsNullOrEmpty(ffprobePath))
                                throw new InvalidOperationException("ffmpeg/ffprobe not found; configure FfmpegDir or install ffmpeg.");
                            sheets = await BuildContactSheetsAsync(video.FullPath, ffmpegPath, ffprobePath, cfg, authCts.Token).ConfigureAwait(false);
                        }

                        if (sheets is null || sheets.Count == 0)
                            throw new InvalidOperationException("No contact sheet images were produced.");

                        Emit(options, new TitleProgressEvent(
                            "sheet",
                            UtcNowIso(),
                            ContentKey: video.ContentKey,
                            File: video.RelativePath,
                            Message: $"Built {sheets.Count} contact sheet(s)."));

                        string userPrompt = FormatUserPrompt(userTemplate, video, maxTitleLen, maxSummaryLen, examples);
                        if (maxTags > 0)
                            userPrompt += $"\nMax tags: {maxTags}";
                        var parsed = await CallVisionLlmWithRetryAsync(
                            httpClient,
                            cfg,
                            systemPrompt,
                            userPrompt,
                            sheets,
                            options.BaseRetryDelay,
                            delayAsync,
                            attempt => Emit(options, new TitleProgressEvent(
                                "llm_retry",
                                UtcNowIso(),
                                ContentKey: video.ContentKey,
                                File: video.RelativePath,
                                Attempt: attempt,
                                Message: $"Retrying transient LLM error (attempt {attempt}).")),
                            authCts.Token).ConfigureAwait(false);

                        var stateRec = new TitleStateRecord
                        {
                            ContentKey = video.ContentKey,
                            Status = "ok",
                            Title = parsed.Title,
                            Summary = parsed.Summary,
                            Evidence = parsed.Evidence.ToList(),
                            Tags = maxTags > 0 ? NormalizeTags(parsed.Tags, maxTags) : null,
                            PromptVersion = cfg.PromptVersion,
                            Model = cfg.Model,
                            OriginalName = video.FileName,
                            Folder = video.Folder,
                            Size = video.Size,
                            MtimeUnix = video.MtimeUnix,
                            UpdatedAt = UtcNowIso(),
                        };

                        if (!options.DryRun)
                            PersistStateRecord(options.StateDir, stateRec);

                        lock (stateLock)
                        {
                            newlyResolved[video.ContentKey] = stateRec;
                            cachedByKey[video.ContentKey] = stateRec;
                        }

                        Interlocked.Increment(ref succeeded);
                        int doneNow = Interlocked.Increment(ref doneCounter);
                        Emit(options, new TitleProgressEvent(
                            "llm_ok",
                            UtcNowIso(),
                            ContentKey: video.ContentKey,
                            File: video.RelativePath,
                            Title: parsed.Title,
                            Done: doneNow,
                            Total: totalTodo));
                    }
                    catch (TitleAuthException authEx)
                    {
                        string safeMsg = RedactSecret(authEx.Message, cfg.ApiKey);
                        lock (errorLock)
                        {
                            if (!authFailed)
                            {
                                authFailed = true;
                                errors.Add($"AUTH {authEx.StatusCode}: {safeMsg}");
                            }
                        }
                        Interlocked.Increment(ref failed);
                        Emit(options, new TitleProgressEvent(
                            "auth_failed",
                            UtcNowIso(),
                            ContentKey: video.ContentKey,
                            File: video.RelativePath,
                            Message: $"Authentication error ({authEx.StatusCode}); aborting remaining batch."));
                        authCts.Cancel();
                    }
                    catch (OperationCanceledException) when (authCts.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        // Cancelled due to auth failure in sibling task; do not poison cache.
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        string safeMsg = RedactSecret(ex.Message, cfg.ApiKey);
                        lock (errorLock)
                        {
                            errors.Add($"{video.RelativePath}: {safeMsg}");
                        }

                        if (!options.DryRun)
                        {
                            var errRec = new TitleStateRecord
                            {
                                ContentKey = video.ContentKey,
                                Status = "error",
                                PromptVersion = cfg.PromptVersion,
                                Model = cfg.Model,
                                OriginalName = video.FileName,
                                Folder = video.Folder,
                                Size = video.Size,
                                MtimeUnix = video.MtimeUnix,
                                Error = safeMsg,
                                UpdatedAt = UtcNowIso(),
                            };
                            TryPersistStateRecord(options.StateDir, errRec);
                        }

                        Interlocked.Increment(ref failed);
                        int doneNow = Interlocked.Increment(ref doneCounter);
                        Emit(options, new TitleProgressEvent(
                            "llm_error",
                            UtcNowIso(),
                            ContentKey: video.ContentKey,
                            File: video.RelativePath,
                            Message: safeMsg,
                            Done: doneNow,
                            Total: totalTodo));
                    }
                    finally
                    {
                        if (entered) gate.Release();
                    }
                }).ToList();

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            finally
            {
                if (ownsClient) httpClient.Dispose();
            }
        }

        // Update summaries.json atomically for resolved titles (unless DryRun).
        string summariesPath = string.IsNullOrWhiteSpace(options.SummariesFile) ? "" : Path.GetFullPath(options.SummariesFile);
        if (!options.DryRun && !string.IsNullOrWhiteSpace(summariesPath) && cachedByKey.Count > 0)
        {
            var summaries = LoadSummaries(summariesPath);
            bool changed = false;
            foreach (var rec in cachedByKey.Values)
            {
                if (!string.Equals(rec.Status, "ok", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(rec.Title))
                    continue;
                SummaryRecord? existing = summaries.GetValueOrDefault(rec.ContentKey);
                List<string>? mergedTags = rec.Tags is not null
                    ? NormalizeTags(rec.Tags, int.MaxValue)
                    : existing?.Tags;
                if (existing is null
                    || existing.Title != rec.Title
                    || existing.Summary != (rec.Summary ?? "")
                    || existing.PromptVersion != rec.PromptVersion
                    || !TagsEqual(existing.Tags, mergedTags))
                {
                    summaries[rec.ContentKey] = new SummaryRecord
                    {
                        ContentKey = rec.ContentKey,
                        Title = rec.Title!,
                        Summary = rec.Summary ?? "",
                        Evidence = rec.Evidence ?? new List<string>(),
                        Tags = mergedTags is { Count: > 0 } ? mergedTags : null,
                        Model = rec.Model,
                        PromptVersion = rec.PromptVersion,
                        UpdatedAt = string.IsNullOrWhiteSpace(rec.UpdatedAt) ? UtcNowIso() : rec.UpdatedAt,
                    };
                    changed = true;
                }
            }
            if (changed)
                AtomicFile.WriteJson(summariesPath, summaries);
        }

        // Apply renames deterministically in ordinal relative path order (strictly by ContentKey).
        int renamed = 0;
        int skipped = 0;
        string batchId = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
                         + "-" + Guid.NewGuid().ToString("N")[..6];
        var renameLogDoc = !options.DryRun && !string.IsNullOrWhiteSpace(options.RenameLogFile)
            ? LoadRenameLog(options.RenameLogFile)
            : new RenameLogDocument();

        var folderExistingNames = new Dictionary<string, HashSet<string>>(GetPathComparer());
        var folderSeenKeys = new Dictionary<string, HashSet<string>>(GetPathComparer());

        string sanitizedDupSuffix = !string.IsNullOrWhiteSpace(options.DuplicateSuffix)
            ? SanitizeFileNameStem(options.DuplicateSuffix, 24)
            : "";
        string dupSuffix = string.IsNullOrEmpty(sanitizedDupSuffix) ? "" : " " + sanitizedDupSuffix;

        // Stable primary selection independent of "(dup)" ASCII sort flipping:
        // keep already-suffixed files as duplicates, prefer earlier mtime, then stripped stem and path.
        var sortedForRename = candidates
            .OrderBy(v => HasDuplicateSuffix(Path.GetFileNameWithoutExtension(v.FileName), dupSuffix) ? 1 : 0)
            .ThenBy(v => v.MtimeUnix)
            .ThenBy(v => StripDuplicateSuffix(Path.GetFileNameWithoutExtension(v.FileName), dupSuffix), StringComparer.Ordinal)
            .ThenBy(v => v.RelativePath, StringComparer.Ordinal)
            .ToList();

        foreach (var video in sortedForRename)
        {
            if (!cachedByKey.TryGetValue(video.ContentKey, out var rec)
                || !string.Equals(rec.Status, "ok", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(rec.Title))
            {
                skipped++;
                continue;
            }

            if (!folderExistingNames.TryGetValue(video.Folder, out var existingNames))
            {
                existingNames = new HashSet<string>(GetPathComparer());
                string dirPath = Path.GetDirectoryName(video.FullPath) ?? options.LibraryRoot;
                if (Directory.Exists(dirPath))
                {
                    foreach (string f in Directory.EnumerateFiles(dirPath))
                        existingNames.Add(Path.GetFileName(f));
                }
                folderExistingNames[video.Folder] = existingNames;
            }

            if (!folderSeenKeys.TryGetValue(video.Folder, out var seenKeys))
            {
                seenKeys = new HashSet<string>(StringComparer.Ordinal);
                folderSeenKeys[video.Folder] = seenKeys;
            }

            bool isDupSibling = !seenKeys.Add(video.ContentKey);
            string ext = Path.GetExtension(video.FileName);
            string rawTitle = SanitizeFileNameStem(rec.Title!, 200);
            if (string.IsNullOrWhiteSpace(rawTitle))
            {
                skipped++;
                continue;
            }

            string stem = Path.GetFileNameWithoutExtension(video.FileName);
            string? resolvedPrefix = ExtractPreservedPrefix(stem, video.Folder, rules, cfg.PreserveSeriesPrefixes);

            string suffix = isDupSibling ? dupSuffix : "";

            // Prefix, its separating space, and duplicate suffix do not consume maxTitleLength budget.
            int effectiveMaxLen = resolvedPrefix is { Length: > 0 }
                ? Math.Min(200, resolvedPrefix.Length + 1 + maxTitleLen)
                : maxTitleLen;
            string finalTitle = ApplyPreservedPrefix(resolvedPrefix, rawTitle, maxTitleLen, effectiveMaxLen);
            int composeMaxLen = Math.Min(200, effectiveMaxLen + suffix.Length);
            string desiredName = ComposeTargetName(finalTitle, suffix, ext, composeMaxLen);
            if (string.Equals(video.FileName, desiredName, StringComparison.Ordinal))
            {
                skipped++;
                continue;
            }

            // Pick a collision-free filename in the same folder.
            string targetName = desiredName;
            bool isCaseOnlySameFile = string.Equals(video.FileName, targetName, GetPathComparison());
            if (!isCaseOnlySameFile && existingNames.Contains(targetName))
            {
                int n = 2;
                while (true)
                {
                    string collisionSuffix = $"{suffix}-{n}";
                    int collisionMaxLen = Math.Min(200, effectiveMaxLen + collisionSuffix.Length);
                    string candidateName = ComposeTargetName(finalTitle, collisionSuffix, ext, collisionMaxLen);
                    if (string.Equals(video.FileName, candidateName, StringComparison.Ordinal))
                    {
                        targetName = candidateName;
                        break;
                    }
                    if (!existingNames.Contains(candidateName))
                    {
                        targetName = candidateName;
                        break;
                    }
                    n++;
                }
            }

            if (string.Equals(video.FileName, targetName, StringComparison.Ordinal))
            {
                skipped++;
                continue;
            }

            string newRel = string.IsNullOrEmpty(video.Folder)
                ? targetName
                : ContentFingerprint.NormalizeRelativePath($"{video.Folder}/{targetName}");

            if (options.DryRun)
            {
                existingNames.Remove(video.FileName);
                existingNames.Add(targetName);
                dryRunItems.Add(new TitleDryRunItem(
                    video.ContentKey,
                    video.RelativePath,
                    newRel,
                    rec.Title!,
                    rec.Summary,
                    FromCache: !newlyResolved.ContainsKey(video.ContentKey),
                    IsDuplicateSibling: isDupSibling,
                    Tags: rec.Tags is { Count: > 0 } ? new List<string>(rec.Tags) : null));
                Emit(options, new TitleProgressEvent(
                    "dry_run",
                    UtcNowIso(),
                    ContentKey: video.ContentKey,
                    File: video.RelativePath,
                    Title: targetName));
                continue;
            }

            try
            {
                string dirPath = Path.GetDirectoryName(video.FullPath) ?? options.LibraryRoot;
                string targetFullPath = Path.Combine(dirPath, targetName);
                SafeFileMove(video.FullPath, targetFullPath);

                existingNames.Remove(video.FileName);
                existingNames.Add(targetName);
                renamed++;

                if (!string.IsNullOrWhiteSpace(options.RenameLogFile))
                {
                    renameLogDoc.Entries.Add(new RenameLogEntry
                    {
                        Old = video.RelativePath,
                        New = newRel,
                        ContentKey = video.ContentKey,
                        Title = rec.Title!,
                        RenamedAt = UtcNowIso(),
                        BatchId = batchId,
                    });
                    // Persist incrementally so an interrupt never loses completed rename mappings.
                    AtomicFile.WriteJson(options.RenameLogFile, renameLogDoc);
                }

                Emit(options, new TitleProgressEvent(
                    "renamed",
                    UtcNowIso(),
                    ContentKey: video.ContentKey,
                    File: video.RelativePath,
                    Title: targetName));
            }
            catch (Exception ex)
            {
                string safeMsg = RedactSecret(ex.Message, cfg.ApiKey);
                lock (errorLock)
                {
                    errors.Add($"Rename failed ({video.RelativePath} -> {targetName}): {safeMsg}");
                }
                failed++;
            }
        }

        Emit(options, new TitleProgressEvent(
            "done",
            UtcNowIso(),
            Message: $"Done: scanned={candidates.Count}, cached={cachedCount}, todo={todoCount}, ok={succeeded}, failed={failed}, renamed={renamed}, skipped={skipped}, authFailed={authFailed}."));

        return new TitlePipelineResult
        {
            Scanned = scanned.Count,
            Cached = cachedCount,
            Todo = todoCount,
            Pending = pendingUniqueCount,
            Succeeded = succeeded,
            Failed = failed,
            Renamed = renamed,
            Skipped = skipped,
            AuthFailed = authFailed,
            Errors = errors,
            DryRunItems = dryRunItems,
            SummariesPath = summariesPath,
        };
    }

    /// <summary>Parses strict Vision LLM JSON (strips optional markdown fences, validates title, clamps lengths and optional tags).</summary>
    public static ParsedTitleResponse ParseLlmJson(string rawContent, int maxTitleLength = 40, int maxSummaryLength = 80, int maxTags = 0)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
            throw new InvalidDataException("LLM returned empty content.");

        string cleaned = StripCodeFences(rawContent.Trim());
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(cleaned);
        }
        catch (JsonException)
        {
            int start = cleaned.IndexOf('{');
            int end = cleaned.LastIndexOf('}');
            if (start < 0 || end <= start)
                throw new InvalidDataException("LLM response did not contain a valid JSON object.");
            doc = JsonDocument.Parse(cleaned[start..(end + 1)]);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("LLM JSON payload must be an object.");

            string? rawTitle = TryGetString(root, "title");
            string title = NormalizeWhitespace(rawTitle);
            if (string.IsNullOrEmpty(title))
                throw new InvalidDataException("LLM JSON missing non-empty 'title'.");

            title = TruncateSafe(title, Math.Max(1, maxTitleLength));
            string summary = TruncateSafe(NormalizeWhitespace(TryGetString(root, "summary")), Math.Max(0, maxSummaryLength));

            var evidence = new List<string>(6);
            if (TryGetPropertyIgnoreCase(root, "evidence", out var evEl) && evEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in evEl.EnumerateArray())
                {
                    if (evidence.Count >= 6) break;
                    string? s = item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString();
                    string norm = TruncateSafe(NormalizeWhitespace(s), 200);
                    if (!string.IsNullOrEmpty(norm))
                        evidence.Add(norm);
                }
            }

            List<string>? tags = null;
            if (maxTags > 0)
            {
                var rawTags = new List<string>();
                if (TryGetPropertyIgnoreCase(root, "tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in tagsEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                            rawTags.Add(s);
                    }
                }
                tags = NormalizeTags(rawTags, maxTags);
            }

            return new ParsedTitleResponse(title, summary, evidence, tags);
        }
    }

    /// <summary>Trims, strips leading '#', normalizes whitespace, deduplicates case-insensitively, and caps tags.</summary>
    public static List<string> NormalizeTags(IEnumerable<string>? rawTags, int maxTags)
    {
        var result = new List<string>();
        if (rawTags is null || maxTags <= 0)
            return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in rawTags)
        {
            if (result.Count >= maxTags) break;
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string cleaned = NormalizeWhitespace(raw.Trim().TrimStart('#'));
            cleaned = TruncateSafe(cleaned, 32);
            if (string.IsNullOrEmpty(cleaned)) continue;
            if (seen.Add(cleaned))
                result.Add(cleaned);
        }
        return result;
    }

    /// <summary>Computes lower-region-weighted frame-to-frame motion scores on raw 8-bit grayscale frames.</summary>
    public static double[] ComputeMotionScores(ReadOnlySpan<byte> rawFrames, int width, int height)
    {
        if (width <= 0 || height <= 0) return Array.Empty<double>();
        int frameSize = width * height;
        int frameCount = rawFrames.Length / frameSize;
        if (frameCount <= 0) return Array.Empty<double>();

        double[] scores = new double[frameCount];
        if (frameCount == 1) return scores;

        // Weight the lower 38% region (subtitle area) higher than the upper 62%.
        int splitRow = (int)Math.Round(height * 0.62);
        const double upperWeight = 1.0;
        const double lowerWeight = 2.5;
        double totalWeight = (splitRow * width * upperWeight) + ((height - splitRow) * width * lowerWeight);
        if (totalWeight <= 0) return scores;

        for (int f = 1; f < frameCount; f++)
        {
            ReadOnlySpan<byte> prev = rawFrames.Slice((f - 1) * frameSize, frameSize);
            ReadOnlySpan<byte> curr = rawFrames.Slice(f * frameSize, frameSize);

            double sum = 0;
            int splitIdx = splitRow * width;
            for (int i = 0; i < splitIdx; i++)
                sum += Math.Abs(curr[i] - prev[i]) * upperWeight;
            for (int i = splitIdx; i < frameSize; i++)
                sum += Math.Abs(curr[i] - prev[i]) * lowerWeight;

            scores[f] = sum / totalWeight;
        }

        return scores;
    }

    /// <summary>Selects the highest-motion timestamp in each equal duration segment.</summary>
    public static double[] PickSegmentTimestamps(double durationSeconds, double scanFps, ReadOnlySpan<double> motionScores, int targetCount)
    {
        int count = Math.Max(1, targetCount);
        double duration = Math.Max(0.1, durationSeconds);
        double startPad = duration > 30 ? duration * 0.02 : 0;
        double endPad = duration > 30 ? duration * 0.98 : duration;
        double span = Math.Max(0.1, endPad - startPad);
        double segLen = span / count;

        double[] result = new double[count];
        for (int s = 0; s < count; s++)
        {
            double segStart = startPad + s * segLen;
            double segEnd = segStart + segLen;
            double bestTime = segStart + segLen * 0.5;
            double bestScore = -1;

            if (scanFps > 0 && motionScores.Length > 0)
            {
                int iStart = Math.Clamp((int)Math.Floor(segStart * scanFps), 0, motionScores.Length - 1);
                int iEnd = Math.Clamp((int)Math.Ceiling(segEnd * scanFps), iStart, motionScores.Length - 1);
                for (int i = iStart; i <= iEnd; i++)
                {
                    if (motionScores[i] > bestScore)
                    {
                        bestScore = motionScores[i];
                        bestTime = Math.Clamp(i / scanFps, 0, Math.Max(0, duration - 0.1));
                    }
                }
            }

            result[s] = bestTime;
        }

        return result;
    }

    /// <summary>Sanitizes a title into a cross-platform safe filename stem.</summary>
    public static string SanitizeFileNameStem(string input, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(input.Length);
        foreach (char ch in input)
        {
            if (ch < 0x20 || ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' || Array.IndexOf(invalid, ch) >= 0)
                sb.Append(' ');
            else
                sb.Append(ch);
        }

        string cleaned = NormalizeWhitespace(sb.ToString()).TrimEnd('.', ' ');
        if (string.IsNullOrEmpty(cleaned)) return "";
        if (WindowsReservedNames.Contains(cleaned))
            cleaned += "_";

        return TruncateSafe(cleaned, Math.Max(1, maxLength)).TrimEnd('.', ' ');
    }

    /// <summary>Builds a normalized OpenAI-compatible chat completions endpoint URL.</summary>
    public static string NormalizeChatCompletionsUrl(string baseUrl)
    {
        string trimmed = (baseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed))
            throw new InvalidOperationException("TitlePipeline BaseUrl is required.");
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return trimmed + "/chat/completions";
        return trimmed + "/v1/chat/completions";
    }

    private static async Task<ParsedTitleResponse> CallVisionLlmWithRetryAsync(
        HttpClient httpClient,
        TitlePipelineConfig cfg,
        string systemPrompt,
        string userPrompt,
        IReadOnlyList<byte[]> sheetJpegs,
        TimeSpan baseRetryDelay,
        Func<TimeSpan, CancellationToken, Task> delayAsync,
        Action<int> onRetry,
        CancellationToken ct)
    {
        string endpoint = NormalizeChatCompletionsUrl(cfg.BaseUrl);
        int timeoutSec = Math.Clamp(cfg.TimeoutSeconds, 10, 600);
        int maxTitleLen = Math.Max(8, cfg.MaxTitleLength);
        int maxSummaryLen = Math.Max(16, cfg.MaxSummaryLength);

        var userContent = new List<object>(sheetJpegs.Count + 1)
        {
            new { type = "text", text = userPrompt },
        };
        foreach (byte[] jpg in sheetJpegs)
        {
            string b64 = Convert.ToBase64String(jpg);
            userContent.Add(new
            {
                type = "image_url",
                image_url = new { url = "data:image/jpeg;base64," + b64 },
            });
        }

        var bodyObj = new Dictionary<string, object?>
        {
            ["model"] = cfg.Model,
            ["temperature"] = cfg.Temperature,
            ["messages"] = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userContent },
            },
        };
        if (!string.IsNullOrWhiteSpace(cfg.ReasoningEffort))
            bodyObj["reasoning_effort"] = cfg.ReasoningEffort.Trim();
        string jsonBody = JsonSerializer.Serialize(bodyObj, new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });

        const int maxAttempts = 4;
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrWhiteSpace(cfg.ApiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.ApiKey);

            if (cfg.ExtraHeaders is not null)
            {
                foreach (var kv in cfg.ExtraHeaders)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key))
                        req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }
            }

            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

            HttpResponseMessage? resp = null;
            try
            {
                resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseContentRead, reqCts.Token).ConfigureAwait(false);
                int status = (int)resp.StatusCode;
                string respBody = await resp.Content.ReadAsStringAsync(reqCts.Token).ConfigureAwait(false);

                if (status is 401 or 403)
                {
                    throw new TitleAuthException(status, $"LLM rejected credentials with HTTP {status}.");
                }

                if (resp.IsSuccessStatusCode)
                {
                    int maxTags = cfg.EnableTags ? Math.Clamp(cfg.MaxTags, 1, 32) : 0;
                    string assistantText = ExtractAssistantContent(respBody);
                    return ParseLlmJson(assistantText, maxTitleLen, maxSummaryLen, maxTags);
                }

                if (Array.IndexOf(RetryStatusCodes, status) >= 0 && attempt < maxAttempts)
                {
                    TimeSpan wait = ComputeRetryDelay(resp.Headers.RetryAfter, baseRetryDelay, attempt);
                    onRetry(attempt);
                    await delayAsync(wait, ct).ConfigureAwait(false);
                    continue;
                }

                throw new HttpRequestException($"LLM returned HTTP {status}: {TruncateSafe(RedactSecret(respBody, cfg.ApiKey), 300)}");
            }
            catch (TitleAuthException)
            {
                throw;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && attempt < maxAttempts)
            {
                TimeSpan wait = ComputeRetryDelay(null, baseRetryDelay, attempt);
                onRetry(attempt);
                await delayAsync(wait, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < maxAttempts)
            {
                TimeSpan wait = ComputeRetryDelay(null, baseRetryDelay, attempt);
                onRetry(attempt);
                await delayAsync(wait, ct).ConfigureAwait(false);
            }
            finally
            {
                resp?.Dispose();
            }
        }
    }

    private static TimeSpan ComputeRetryDelay(RetryConditionHeaderValue? retryAfter, TimeSpan baseDelay, int attempt)
    {
        if (retryAfter is not null)
        {
            if (retryAfter.Delta.HasValue)
                return ClampDelay(retryAfter.Delta.Value);
            if (retryAfter.Date.HasValue)
            {
                TimeSpan delta = retryAfter.Date.Value - DateTimeOffset.UtcNow;
                if (delta > TimeSpan.Zero)
                    return ClampDelay(delta);
            }
        }

        double factor = Math.Pow(2, Math.Max(0, attempt - 1));
        double ms = baseDelay.TotalMilliseconds * factor;
        return ClampDelay(TimeSpan.FromMilliseconds(ms));
    }

    private static TimeSpan ClampDelay(TimeSpan delay)
    {
        if (delay < TimeSpan.Zero) return TimeSpan.Zero;
        if (delay > TimeSpan.FromSeconds(60)) return TimeSpan.FromSeconds(60);
        return delay;
    }

    private static string ExtractAssistantContent(string responseJson)
    {
        using var doc = JsonDocument.Parse(responseJson);
        var root = doc.RootElement;
        if (!TryGetPropertyIgnoreCase(root, "choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
        {
            throw new InvalidDataException("LLM response contained no choices.");
        }

        var first = choices[0];
        if (!TryGetPropertyIgnoreCase(first, "message", out var msg)
            || !TryGetPropertyIgnoreCase(msg, "content", out var content))
        {
            throw new InvalidDataException("LLM response choice missing message.content.");
        }

        if (content.ValueKind == JsonValueKind.String)
            return content.GetString() ?? "";

        if (content.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.String)
                {
                    sb.Append(part.GetString());
                }
                else if (part.ValueKind == JsonValueKind.Object && TryGetString(part, "text") is { } txt)
                {
                    sb.Append(txt);
                }
            }
            return sb.ToString();
        }

        return content.ToString();
    }

    private static async Task<IReadOnlyList<byte[]>> BuildContactSheetsAsync(
        string videoPath,
        string ffmpegPath,
        string ffprobePath,
        TitlePipelineConfig cfg,
        CancellationToken ct)
    {
        double duration = await ProbeDurationAsync(ffprobePath, videoPath, ct).ConfigureAwait(false);
        int frameCount = Math.Clamp(cfg.FrameCount, 1, 36);
        int perSheet = Math.Clamp(cfg.FramesPerSheet, 1, 12);

        const int scanW = 160;
        const int scanH = 90;
        double scanFps = Math.Clamp(180.0 / Math.Max(duration, 1.0), 0.1, 2.0);
        double[] motionScores = Array.Empty<double>();

        try
        {
            string vf = string.Create(CultureInfo.InvariantCulture, $"fps={scanFps:F4},scale={scanW}:{scanH}:flags=area");
            var scanArgs = new[]
            {
                "-v", "error",
                "-i", videoPath,
                "-vf", vf,
                "-f", "rawvideo",
                "-pix_fmt", "gray",
                "-",
            };
            var scanRes = await ProcessProbe.RunCaptureBytesAsync(ffmpegPath, scanArgs, TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);
            if (scanRes.ExitCode == 0 && scanRes.StdOut.Length >= scanW * scanH)
                motionScores = ComputeMotionScores(scanRes.StdOut, scanW, scanH);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fall back to evenly spaced segment midpoints if grayscale scan fails.
        }

        double[] timestamps = PickSegmentTimestamps(duration, scanFps, motionScores, frameCount);

        string tempDir = Path.Combine(Path.GetTempPath(), "nwzl-sheets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var extracted = new List<string>(timestamps.Length);
            for (int i = 0; i < timestamps.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                string frameOut = Path.Combine(tempDir, $"frame_{i:D3}.jpg");
                bool ok = await ExtractFrameWithFallbackAsync(ffmpegPath, videoPath, timestamps[i], duration, frameOut, ct).ConfigureAwait(false);
                if (ok) extracted.Add(frameOut);
            }

            if (extracted.Count == 0)
                throw new InvalidOperationException("Failed to extract any video frames.");

            var sheets = new List<byte[]>();
            int sheetIdx = 0;
            for (int offset = 0; offset < extracted.Count; offset += perSheet)
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(perSheet, extracted.Count - offset);
                string sheetSubDir = Path.Combine(tempDir, $"sheet_{sheetIdx:D2}");
                Directory.CreateDirectory(sheetSubDir);

                for (int k = 0; k < count; k++)
                    File.Copy(extracted[offset + k], Path.Combine(sheetSubDir, $"f_{k:D3}.jpg"), overwrite: true);

                string sheetOut = Path.Combine(tempDir, $"sheet_{sheetIdx:D2}.jpg");
                string pattern = Path.Combine(sheetSubDir, "f_%03d.jpg");
                string vfTile = $"scale=960:540:force_original_aspect_ratio=decrease,pad=960:540:(ow-iw)/2:(oh-ih)/2,tile=1x{count}";
                var tileArgs = new[]
                {
                    "-v", "error",
                    "-y",
                    "-framerate", "1",
                    "-i", pattern,
                    "-vf", vfTile,
                    "-frames:v", "1",
                    "-q:v", "3",
                    sheetOut,
                };
                var tileRes = await ProcessProbe.RunCaptureAsync(ffmpegPath, tileArgs, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
                if (tileRes.ExitCode == 0 && File.Exists(sheetOut) && new FileInfo(sheetOut).Length > 0)
                {
                    sheets.Add(await File.ReadAllBytesAsync(sheetOut, ct).ConfigureAwait(false));
                }
                else
                {
                    // Graceful fallback: send first extracted frame in this group if tiling fails.
                    sheets.Add(await File.ReadAllBytesAsync(extracted[offset], ct).ConfigureAwait(false));
                }
                sheetIdx++;
            }

            return sheets;
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    private static async Task<bool> ExtractFrameWithFallbackAsync(
        string ffmpegPath,
        string videoPath,
        double targetSeconds,
        double durationSeconds,
        string outputPath,
        CancellationToken ct)
    {
        double maxTs = Math.Max(0, durationSeconds - 0.1);
        double[] attempts = new double[1 + FallbackOffsetsSeconds.Length];
        attempts[0] = Math.Clamp(targetSeconds, 0, maxTs);
        for (int i = 0; i < FallbackOffsetsSeconds.Length; i++)
            attempts[i + 1] = Math.Clamp(targetSeconds + FallbackOffsetsSeconds[i], 0, maxTs);

        foreach (double ts in attempts.Distinct())
        {
            var args = new[]
            {
                "-v", "error",
                "-y",
                "-ss", ts.ToString("F3", CultureInfo.InvariantCulture),
                "-i", videoPath,
                "-frames:v", "1",
                "-vf", "scale=960:-2",
                "-q:v", "3",
                outputPath,
            };
            var res = await ProcessProbe.RunCaptureAsync(ffmpegPath, args, TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
            if (res.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
                return true;
        }

        return false;
    }

    private static async Task<double> ProbeDurationAsync(string ffprobePath, string videoPath, CancellationToken ct)
    {
        var args = new[]
        {
            "-v", "error",
            "-show_entries", "format=duration",
            "-of", "json",
            videoPath,
        };
        var res = await ProcessProbe.RunCaptureAsync(ffprobePath, args, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StdOut))
            throw new InvalidOperationException($"ffprobe failed for {Path.GetFileName(videoPath)}: {res.StdErr.Trim()}");

        using var doc = JsonDocument.Parse(res.StdOut);
        if (TryGetPropertyIgnoreCase(doc.RootElement, "format", out var fmt)
            && TryGetPropertyIgnoreCase(fmt, "duration", out var durEl))
        {
            if (durEl.ValueKind == JsonValueKind.String
                && double.TryParse(durEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double ds)
                && ds > 0)
                return ds;
            if (durEl.ValueKind == JsonValueKind.Number && durEl.TryGetDouble(out double dn) && dn > 0)
                return dn;
        }

        throw new InvalidOperationException($"ffprobe returned invalid duration for {Path.GetFileName(videoPath)}.");
    }

    private static List<CompiledNamingRule> CompileNamingRules(List<NamingRuleConfig>? configured, List<string> errors)
    {
        var source = configured is { Count: > 0 } ? configured : DefaultNamingRules;
        var compiled = new List<CompiledNamingRule>(source.Count);
        foreach (var rule in source)
        {
            if (string.IsNullOrWhiteSpace(rule.Pattern)) continue;
            try
            {
                compiled.Add(new CompiledNamingRule(
                    rule,
                    new Regex(rule.Pattern, RegexOptions.CultureInvariant, RegexTimeout)));
            }
            catch (Exception ex)
            {
                errors.Add($"Invalid naming rule '{rule.Name}': {ex.Message}");
            }
        }
        return compiled;
    }

    private static string? ExtractNamingHint(string fileStem, IReadOnlyList<CompiledNamingRule> rules)
    {
        foreach (var rule in rules)
        {
            Match m;
            try
            {
                m = rule.Regex.Match(fileStem);
            }
            catch (RegexMatchTimeoutException)
            {
                continue;
            }
            if (!m.Success) continue;

            string kind = (rule.Config.Kind ?? "ep").Trim().ToLowerInvariant();
            switch (kind)
            {
                case "date":
                    string month = GetGroupValue(m, rule.Config.MonthGroup);
                    string day = GetGroupValue(m, rule.Config.DayGroup);
                    string year = m.Groups.Count > 1 && m.Groups[1].Value.Length == 4 && rule.Config.MonthGroup != 1
                        ? m.Groups[1].Value
                        : "";
                    if (!string.IsNullOrEmpty(month) && !string.IsNullOrEmpty(day))
                        return !string.IsNullOrEmpty(year) ? $"date {year}-{month.PadLeft(2, '0')}-{day.PadLeft(2, '0')}" : $"date {month.PadLeft(2, '0')}-{day.PadLeft(2, '0')}";
                    break;
                case "ep_preview":
                    string previewEp = GetGroupValue(m, rule.Config.EpisodeGroup);
                    if (!string.IsNullOrEmpty(previewEp)) return $"preview #{previewEp}";
                    break;
                case "extra":
                    return "extra clip";
                default:
                    string ep = GetGroupValue(m, rule.Config.EpisodeGroup);
                    if (!string.IsNullOrEmpty(ep)) return $"entry #{ep}";
                    break;
            }
        }
        return null;
    }

    private static string? ExtractPreservedPrefix(
        string fileStem,
        string folder,
        IReadOnlyList<CompiledNamingRule> rules,
        bool preserveSeriesPrefixes)
    {
        if (string.IsNullOrWhiteSpace(fileStem)) return null;
        string trimmedStem = fileStem.Trim();

        // 1. User-configured naming rules with PrefixFormat or PreservePrefix = true take precedence in order.
        foreach (var rule in rules)
        {
            bool hasFormat = !string.IsNullOrWhiteSpace(rule.Config.PrefixFormat);
            if (!hasFormat && !rule.Config.PreservePrefix) continue;

            Match m;
            try { m = rule.Regex.Match(trimmedStem); }
            catch (RegexMatchTimeoutException) { continue; }
            if (!m.Success) continue;

            if (hasFormat)
            {
                string? rendered = RenderPrefixFormat(rule.Config.PrefixFormat!, m, rule.Config, folder);
                if (!string.IsNullOrWhiteSpace(rendered))
                    return rendered;
                continue;
            }

            string raw = m.Value.Trim().TrimEnd('_', '-', '·', ':', '：', '、');
            string clean = SanitizeFileNameStem(raw, 48);
            if (!string.IsNullOrWhiteSpace(clean))
                return clean;
        }

        // 2. Built-in neutral series/episode/extra prefixes (never touches plain numeric prefixes like 02_clip).
        if (preserveSeriesPrefixes)
        {
            try
            {
                var m = BuiltInSeriesPrefixRegex.Match(trimmedStem);
                if (m.Success)
                {
                    string clean = SanitizeFileNameStem(m.Value.Trim(), 48);
                    if (!string.IsNullOrWhiteSpace(clean))
                        return clean;
                }
            }
            catch (RegexMatchTimeoutException) { }
        }

        return null;
    }

    private static string? RenderPrefixFormat(string template, Match m, NamingRuleConfig cfg, string folder)
    {
        string leafFolder = GetLeafFolderName(folder);
        string relFolder = string.IsNullOrWhiteSpace(folder) ? "" : folder.Replace('/', ' ').Trim();
        bool missingRequired = false;

        string rendered;
        try
        {
            rendered = PrefixTokenRegex.Replace(template, token =>
            {
                string key = token.Groups[1].Value;
                string? format = token.Groups[2].Success ? token.Groups[2].Value : null;
                string keyLower = key.ToLowerInvariant();

                string value;
                bool allowEmpty = false;
                switch (keyLower)
                {
                    case "folder":
                    case "src":
                        value = leafFolder;
                        allowEmpty = true;
                        break;
                    case "relfolder":
                    case "fullfolder":
                        value = relFolder;
                        allowEmpty = true;
                        break;
                    case "match":
                        value = m.Value.Trim();
                        break;
                    case "ep":
                    case "episode":
                        value = GetGroupValue(m, cfg.EpisodeGroup);
                        break;
                    case "year":
                    case "y":
                        value = m.Groups.Count > 1 && cfg.MonthGroup != 1 && m.Groups[1].Value.Length == 4
                            ? m.Groups[1].Value
                            : "";
                        break;
                    case "month":
                    case "m":
                        value = GetGroupValue(m, cfg.MonthGroup);
                        break;
                    case "day":
                    case "d":
                        value = GetGroupValue(m, cfg.DayGroup);
                        break;
                    case "group":
                        if (!string.IsNullOrEmpty(format)
                            && int.TryParse(format, NumberStyles.Integer, CultureInfo.InvariantCulture, out int gIdx))
                        {
                            value = GetGroupValue(m, gIdx);
                            format = null;
                        }
                        else
                        {
                            value = "";
                        }
                        break;
                    default:
                        if (keyLower.StartsWith("group", StringComparison.Ordinal)
                            && int.TryParse(keyLower.AsSpan(5), NumberStyles.Integer, CultureInfo.InvariantCulture, out int gn))
                        {
                            value = GetGroupValue(m, gn);
                        }
                        else if (int.TryParse(keyLower, NumberStyles.Integer, CultureInfo.InvariantCulture, out int numIdx))
                        {
                            value = GetGroupValue(m, numIdx);
                        }
                        else
                        {
                            return token.Value;
                        }
                        break;
                }

                if (string.IsNullOrEmpty(value))
                {
                    if (!allowEmpty) missingRequired = true;
                    return "";
                }

                return FormatTokenValue(value, format);
            });
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        if (missingRequired)
            return null;

        string clean = SanitizeFileNameStem(rendered, 48);
        return string.IsNullOrWhiteSpace(clean) ? null : clean;
    }

    private static string GetLeafFolderName(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return "";
        string norm = folder.Replace('\\', '/').TrimEnd('/');
        int slash = norm.LastIndexOf('/');
        return slash >= 0 ? norm[(slash + 1)..] : norm;
    }

    private static string FormatTokenValue(string rawValue, string? format)
    {
        if (string.IsNullOrWhiteSpace(format))
            return rawValue;

        string fmt = format.Trim();
        if (int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num))
        {
            try
            {
                var pyMatch = PythonIntFormatRegex.Match(fmt);
                if (pyMatch.Success
                    && int.TryParse(pyMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int width)
                    && width is >= 1 and <= 12)
                {
                    return num.ToString($"D{width}", CultureInfo.InvariantCulture);
                }
                return num.ToString(fmt, CultureInfo.InvariantCulture);
            }
            catch (FormatException)
            {
                return rawValue;
            }
            catch (RegexMatchTimeoutException)
            {
                return rawValue;
            }
        }

        return rawValue;
    }

    private static string ApplyPreservedPrefix(string? prefix, string rawTitle, int maxTitleLength, int maxFinalLength)
    {
        if (string.IsNullOrWhiteSpace(prefix))
            return TruncateSafe(rawTitle, maxTitleLength).TrimEnd('.', ' ');

        string normPrefix = WhitespaceCollapse.Replace(prefix.Trim(), "");
        string normTitle = WhitespaceCollapse.Replace(rawTitle.Trim(), "");
        if (normTitle.StartsWith(normPrefix, StringComparison.OrdinalIgnoreCase))
            return TruncateSafe(rawTitle, maxFinalLength).TrimEnd('.', ' ');

        string body = TruncateSafe(rawTitle, maxTitleLength).TrimEnd('.', ' ');
        if (string.IsNullOrEmpty(body))
            return prefix;

        string combined = $"{prefix} {body}";
        return TruncateSafe(combined, maxFinalLength).TrimEnd('.', ' ');
    }

    private static string GetGroupValue(Match m, int groupIdx)
        => groupIdx > 0 && groupIdx < m.Groups.Count ? m.Groups[groupIdx].Value.Trim() : "";

    private static List<TitleVideoItem> ScanVideos(
        string libraryRoot,
        IReadOnlyCollection<string> skipDirs,
        IReadOnlyList<CompiledNamingRule> rules,
        List<string> errors)
    {
        var items = new List<TitleVideoItem>();
        if (string.IsNullOrWhiteSpace(libraryRoot) || !Directory.Exists(libraryRoot))
            return items;

        string rootFull = Path.GetFullPath(libraryRoot);
        var skipSet = new HashSet<string>(skipDirs ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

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
                if (!VideoExtensions.Contains(Path.GetExtension(name))) continue;

                try
                {
                    var (key, size, mtime) = ContentFingerprint.ComputeContentKey(file);
                    string rel = ContentFingerprint.NormalizeRelativePath(Path.GetRelativePath(rootFull, file));
                    int slash = rel.LastIndexOf('/');
                    string folder = slash > 0 ? rel[..slash] : "";
                    string stem = Path.GetFileNameWithoutExtension(name);
                    string? hint = ExtractNamingHint(stem, rules);
                    items.Add(new TitleVideoItem(file, rel, folder, name, key, size, mtime, hint));
                }
                catch (Exception ex)
                {
                    errors.Add($"Scan failed ({file}): {ex.Message}");
                }
            }
        }

        items.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        return items;
    }

    private static string ResolveSystemPrompt(TitlePipelineConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.PromptFile) && File.Exists(cfg.PromptFile))
        {
            string filePrompt = File.ReadAllText(cfg.PromptFile).Trim();
            if (!string.IsNullOrEmpty(filePrompt)) return filePrompt;
        }
        return !string.IsNullOrWhiteSpace(cfg.SystemPrompt) ? cfg.SystemPrompt.Trim() : DefaultSystemPrompt;
    }

    private static string ResolveUserPromptTemplate(TitlePipelineConfig cfg)
        => !string.IsNullOrWhiteSpace(cfg.UserPromptTemplate) ? cfg.UserPromptTemplate : DefaultUserPromptTemplate;

    private static IReadOnlyList<string> ResolveExampleTitles(TitlePipelineConfig cfg)
        => cfg.ExampleTitles is { Count: > 0 } ? cfg.ExampleTitles : DefaultExampleTitles;

    private static string FormatUserPrompt(
        string template,
        TitleVideoItem video,
        int maxTitleLength,
        int maxSummaryLength,
        IReadOnlyList<string> examples)
    {
        string exampleText = string.Join("\n", examples.Select(e => "- " + e));
        return template
            .Replace("{folder}", video.Folder, StringComparison.Ordinal)
            .Replace("{fileName}", video.FileName, StringComparison.Ordinal)
            .Replace("{hint}", video.Hint ?? "none", StringComparison.Ordinal)
            .Replace("{maxTitleLength}", maxTitleLength.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{maxSummaryLength}", maxSummaryLength.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{examples}", exampleText, StringComparison.Ordinal);
    }

    private static bool TryLoadValidCachedRecord(
        string stateDir,
        string contentKey,
        int promptVersion,
        bool allowAnyPromptVersion,
        out TitleStateRecord record)
    {
        record = null!;
        if (string.IsNullOrWhiteSpace(stateDir)) return false;
        string path = Path.Combine(stateDir, $"{contentKey}.json");
        if (!File.Exists(path)) return false;

        try
        {
            var rec = JsonSerializer.Deserialize<TitleStateRecord>(File.ReadAllText(path), CompactDeserializeOpts);
            if (rec is null) return false;
            if (!string.Equals(rec.Status, "ok", StringComparison.OrdinalIgnoreCase)) return false;
            if (string.IsNullOrWhiteSpace(rec.Title)) return false;
            if (!allowAnyPromptVersion && rec.PromptVersion != promptVersion) return false;
            if (string.IsNullOrWhiteSpace(rec.ContentKey)) rec.ContentKey = contentKey;
            record = rec;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void PersistStateRecord(string stateDir, TitleStateRecord record)
    {
        if (string.IsNullOrWhiteSpace(stateDir)) return;
        string path = Path.Combine(stateDir, $"{record.ContentKey}.json");
        AtomicFile.WriteJson(path, record);
    }

    private static void TryPersistStateRecord(string stateDir, TitleStateRecord record)
    {
        try { PersistStateRecord(stateDir, record); }
        catch { /* Best-effort error state recording. */ }
    }

    private static RenameLogDocument LoadRenameLog(string path)
    {
        if (!File.Exists(path)) return new RenameLogDocument();
        try
        {
            return JsonSerializer.Deserialize<RenameLogDocument>(File.ReadAllText(path), CompactDeserializeOpts)
                   ?? new RenameLogDocument();
        }
        catch
        {
            return new RenameLogDocument();
        }
    }

    private static Dictionary<string, SummaryRecord> LoadSummaries(string path)
    {
        if (!File.Exists(path)) return new Dictionary<string, SummaryRecord>(StringComparer.Ordinal);
        try
        {
            var loaded = JsonSerializer.Deserialize<Dictionary<string, SummaryRecord>>(File.ReadAllText(path), CompactDeserializeOpts);
            return loaded is not null
                ? new Dictionary<string, SummaryRecord>(loaded, StringComparer.Ordinal)
                : new Dictionary<string, SummaryRecord>(StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, SummaryRecord>(StringComparer.Ordinal);
        }
    }

    private static bool HasDuplicateSuffix(string stem, string dupSuffix)
        => !string.IsNullOrEmpty(dupSuffix) && StripDuplicateSuffix(stem, dupSuffix).Length != stem.Length;

    private static string StripDuplicateSuffix(string stem, string dupSuffix)
    {
        if (string.IsNullOrEmpty(stem) || string.IsNullOrEmpty(dupSuffix))
            return stem;

        string candidate = stem;
        int dashIdx = candidate.LastIndexOf('-');
        if (dashIdx > 0 && dashIdx < candidate.Length - 1)
        {
            bool allDigits = true;
            for (int i = dashIdx + 1; i < candidate.Length; i++)
            {
                if (!char.IsAsciiDigit(candidate[i]))
                {
                    allDigits = false;
                    break;
                }
            }
            if (allDigits)
                candidate = candidate[..dashIdx];
        }

        if (candidate.EndsWith(dupSuffix, StringComparison.OrdinalIgnoreCase)
            && candidate.Length > dupSuffix.Length)
        {
            return candidate[..^dupSuffix.Length];
        }

        return stem;
    }

    private static string ComposeTargetName(string baseTitle, string suffix, string ext, int maxTitleLength)
    {
        int maxBaseLen = Math.Max(1, maxTitleLength - suffix.Length);
        string trimmedBase = TruncateSafe(baseTitle, maxBaseLen).TrimEnd('.', ' ');
        if (string.IsNullOrEmpty(trimmedBase))
            trimmedBase = "video";
        return $"{trimmedBase}{suffix}{ext}";
    }

    private static void SafeFileMove(string oldFullPath, string newFullPath)
    {
        if (string.Equals(oldFullPath, newFullPath, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(oldFullPath, newFullPath, StringComparison.Ordinal))
        {
            // Two-step rename for case-only changes on case-insensitive filesystems.
            string tmp = $"{oldFullPath}.{Guid.NewGuid():N}.renametmp";
            File.Move(oldFullPath, tmp);
            File.Move(tmp, newFullPath);
            return;
        }
        File.Move(oldFullPath, newFullPath);
    }

    private static string StripCodeFences(string text)
    {
        if (!text.StartsWith("```", StringComparison.Ordinal))
            return text;
        int firstNewLine = text.IndexOf('\n');
        if (firstNewLine < 0) return text.Trim('`').Trim();
        string inner = text[(firstNewLine + 1)..];
        int closingFence = inner.LastIndexOf("```", StringComparison.Ordinal);
        if (closingFence >= 0)
            inner = inner[..closingFence];
        return inner.Trim();
    }

    private static string NormalizeWhitespace(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var sb = new StringBuilder(value.Length);
        bool prevSpace = false;
        foreach (char ch in value.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    private static string TruncateSafe(string value, int maxChars)
    {
        if (maxChars <= 0 || string.IsNullOrEmpty(value)) return "";
        if (value.Length <= maxChars) return value;
        int cut = maxChars;
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
            cut--;
        return value[..cut].TrimEnd();
    }

    private static string RedactSecret(string message, string? secret)
    {
        if (string.IsNullOrEmpty(message) || string.IsNullOrEmpty(secret))
            return message;
        return message.Replace(secret, "***", StringComparison.Ordinal);
    }

    private static void Emit(TitlePipelineOptions options, TitleProgressEvent evt)
    {
        try { options.OnProgress?.Invoke(evt); }
        catch { /* Progress listeners must not disrupt pipeline execution. */ }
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
        => TryGetPropertyIgnoreCase(obj, name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static bool TagsEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        int ac = a?.Count ?? 0;
        int bc = b?.Count ?? 0;
        if (ac != bc) return false;
        for (int i = 0; i < ac; i++)
        {
            if (!string.Equals(a![i], b![i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Reverts file renames recorded in <c>rename-log.json</c> in reverse order so multi-step chains
    /// cleanly unwind. Defaults to dry-run unless <see cref="TitleUndoOptions.Apply"/> is <c>true</c>.
    /// </summary>
    public static Task<TitleUndoResult> UndoAsync(
        TitleUndoOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.LibraryRoot))
            throw new ArgumentException("LibraryRoot is required.", nameof(options));

        bool dryRun = !options.Apply;
        string logPath = string.IsNullOrWhiteSpace(options.RenameLogFile)
            ? ""
            : Path.GetFullPath(options.RenameLogFile);

        if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath))
        {
            return Task.FromResult(new TitleUndoResult
            {
                DryRun = dryRun,
                LogPath = logPath,
            });
        }

        var renameLogDoc = LoadRenameLog(logPath);
        renameLogDoc.Entries ??= new List<RenameLogEntry>();

        var active = new List<(RenameLogEntry Entry, int Index)>();
        for (int i = 0; i < renameLogDoc.Entries.Count; i++)
        {
            var e = renameLogDoc.Entries[i];
            if (string.IsNullOrEmpty(e.RevertedAt))
                active.Add((e, i));
        }

        if (active.Count == 0)
        {
            return Task.FromResult(new TitleUndoResult
            {
                DryRun = dryRun,
                LogPath = logPath,
            });
        }

        string? selectedBatchId = null;
        List<(RenameLogEntry Entry, int Index)> selected;

        if (options.All)
        {
            selected = active.AsEnumerable().Reverse().ToList();
        }
        else if (!string.IsNullOrWhiteSpace(options.BatchId))
        {
            string wanted = options.BatchId.Trim();
            selectedBatchId = wanted;
            selected = active
                .Where(x => string.Equals(x.Entry.BatchId, wanted, StringComparison.OrdinalIgnoreCase))
                .Reverse()
                .ToList();
        }
        else if (options.LastCount is > 0)
        {
            selected = active.TakeLast(options.LastCount.Value).Reverse().ToList();
        }
        else
        {
            var last = active[^1];
            if (!string.IsNullOrWhiteSpace(last.Entry.BatchId))
            {
                selectedBatchId = last.Entry.BatchId;
                selected = active
                    .Where(x => string.Equals(x.Entry.BatchId, selectedBatchId, StringComparison.OrdinalIgnoreCase))
                    .Reverse()
                    .ToList();
            }
            else
            {
                var legacy = new List<(RenameLogEntry Entry, int Index)> { last };
                if (TryParseTimestamp(last.Entry.RenamedAt, out var lastTs))
                {
                    for (int k = active.Count - 2; k >= 0; k--)
                    {
                        var prev = active[k];
                        if (!string.IsNullOrWhiteSpace(prev.Entry.BatchId))
                            break;
                        if (!TryParseTimestamp(prev.Entry.RenamedAt, out var prevTs))
                            break;
                        if ((lastTs - prevTs).Duration() <= TimeSpan.FromMinutes(10))
                            legacy.Add(prev);
                        else
                            break;
                    }
                }
                selected = legacy;
            }
        }

        string rootFull = Path.GetFullPath(options.LibraryRoot);
        var items = new List<TitleUndoEntryResult>(selected.Count);
        var errors = new List<string>();
        int revertedCount = 0;
        int skippedCount = 0;
        int failedCount = 0;

        // Track simulated moves in dry-run so chained renames (A -> B -> C) validate accurately.
        var simulatedMovedFrom = new HashSet<string>(GetPathComparer());
        var simulatedMovedTo = new HashSet<string>(GetPathComparer());

        foreach (var (entry, idx) in selected)
        {
            ct.ThrowIfCancellationRequested();

            if (!TryResolveSafeRelativePath(rootFull, entry.Old, out string originalFull)
                || !TryResolveSafeRelativePath(rootFull, entry.New, out string currentFull))
            {
                string msg = $"Rejected unsafe relative path in rename log: old='{entry.Old}', new='{entry.New}'.";
                errors.Add(msg);
                failedCount++;
                items.Add(new TitleUndoEntryResult(entry.Old, entry.New, entry.BatchId, "failed", msg));
                continue;
            }

            bool isCaseOnlySameFile = string.Equals(currentFull, originalFull, GetPathComparison())
                                      && !string.Equals(currentFull, originalFull, StringComparison.Ordinal);

            bool sourceExists = dryRun
                ? simulatedMovedTo.Contains(currentFull) || (!simulatedMovedFrom.Contains(currentFull) && File.Exists(currentFull))
                : File.Exists(currentFull);

            if (!sourceExists)
            {
                skippedCount++;
                items.Add(new TitleUndoEntryResult(entry.Old, entry.New, entry.BatchId, "missing_source"));
                continue;
            }

            bool targetExists = dryRun
                ? !isCaseOnlySameFile && (simulatedMovedTo.Contains(originalFull) || (!simulatedMovedFrom.Contains(originalFull) && File.Exists(originalFull)))
                : !isCaseOnlySameFile && File.Exists(originalFull);

            if (targetExists)
            {
                skippedCount++;
                items.Add(new TitleUndoEntryResult(entry.Old, entry.New, entry.BatchId, "skipped_conflict"));
                continue;
            }

            if (dryRun)
            {
                simulatedMovedTo.Remove(currentFull);
                simulatedMovedFrom.Add(currentFull);
                simulatedMovedFrom.Remove(originalFull);
                simulatedMovedTo.Add(originalFull);
                items.Add(new TitleUndoEntryResult(entry.Old, entry.New, entry.BatchId, "would_revert"));
                continue;
            }

            try
            {
                string? parentDir = Path.GetDirectoryName(originalFull);
                if (!string.IsNullOrEmpty(parentDir))
                    Directory.CreateDirectory(parentDir);

                SafeFileMove(currentFull, originalFull);
                renameLogDoc.Entries[idx].RevertedAt = UtcNowIso();
                AtomicFile.WriteJson(logPath, renameLogDoc);

                revertedCount++;
                items.Add(new TitleUndoEntryResult(entry.Old, entry.New, entry.BatchId, "reverted"));
            }
            catch (Exception ex)
            {
                string msg = $"Undo failed ({entry.New} -> {entry.Old}): {ex.Message}";
                errors.Add(msg);
                failedCount++;
                items.Add(new TitleUndoEntryResult(entry.Old, entry.New, entry.BatchId, "failed", msg));
            }
        }

        return Task.FromResult(new TitleUndoResult
        {
            DryRun = dryRun,
            LogPath = logPath,
            SelectedBatchId = selectedBatchId,
            TotalCandidates = selected.Count,
            RevertedCount = revertedCount,
            SkippedCount = skippedCount,
            FailedCount = failedCount,
            Items = items,
            Errors = errors,
        });
    }

    private static bool TryParseTimestamp(string? raw, out DateTimeOffset ts)
    {
        ts = default;
        return !string.IsNullOrWhiteSpace(raw)
               && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal, out ts);
    }

    private static bool TryResolveSafeRelativePath(string rootFull, string? relativePath, out string resolvedFull)
    {
        resolvedFull = "";
        if (string.IsNullOrWhiteSpace(relativePath))
            return false;

        if (Path.IsPathRooted(relativePath))
            return false;

        string normalized = relativePath.Replace('\\', '/');
        if (normalized.StartsWith('/'))
            return false;

        // Reject Windows drive-letter prefixes such as "C:foo.mp4" even on non-Windows hosts.
        if (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
            return false;

        foreach (string seg in normalized.Split('/'))
        {
            if (seg == "..")
                return false;
        }

        string osRel = normalized.Replace('/', Path.DirectorySeparatorChar);
        string normRoot = Path.GetFullPath(rootFull).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string prefix = normRoot + Path.DirectorySeparatorChar;
        string candidate = Path.GetFullPath(Path.Combine(normRoot, osRel));

        if (!candidate.StartsWith(prefix, GetPathComparison()))
            return false;

        resolvedFull = candidate;
        return true;
    }

    private static string UtcNowIso() => DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);

    private static StringComparer GetPathComparer()
        => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static StringComparison GetPathComparison()
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
