using System.Text.Encodings.Web;
using System.Text.Json;
using Nwzl.Core.Lanes;

namespace Nwzl.Core.Config;

/// <summary>
/// Unified configuration for nwzl (downloader, lanes, archive, title pipeline, manifest builder, and local media server).
/// All relative paths resolve relative to the config file directory. Secrets can be supplied via environment variables.
/// </summary>
public sealed class NwzlConfig
{
    public string ShareId { get; set; } = "";
    public string OutDir { get; set; } = "downloads";
    public string LibraryRoot { get; set; } = "";
    public string LinksFile { get; set; } = "links.json";
    public string StateFile { get; set; } = "nwzl_state.json";
    public string EventsFile { get; set; } = "nwzl_events.jsonl";
    public string StatusFile { get; set; } = "status.json";
    public string DuplicatesFile { get; set; } = "duplicates.json";
    public string ArchiveFile { get; set; } = "download_archive.json";
    public string ArchiveCsvFile { get; set; } = "download_archive.csv";
    public string ShareTimesFile { get; set; } = "share_times.json";
    public string FfmpegDir { get; set; } = "";

    public List<LaneConfig> Lanes { get; set; } = new()
    {
        new LaneConfig("direct", "direct", "", null, 4),
    };

    public int MonitorPort { get; set; } = 0;

    /// <summary>Optional directory containing usque binary and ports.json.</summary>
    public string UsqueDir { get; set; } = "";

    /// <summary>Optional HTTP proxy for PikPak API calls (e.g. http://127.0.0.1:18000). Env override: NWZL_API_PROXY.</summary>
    public string ApiProxy { get; set; } = "";

    /// <summary>Optional custom account pool directory. Defaults to ~/.pikpak_share_dl when empty.</summary>
    public string AccountPoolDir { get; set; } = "";

    /// <summary>Default download source routing: auto | pikpak | direct | external resolver name.</summary>
    public string DefaultSource { get; set; } = "auto";

    /// <summary>Optional external resolver adapters (e.g. YunX wrapper, OpenList, yt-dlp) implementing the JSON resolver contract.</summary>
    public List<ExternalResolverConfig> ExternalResolvers { get; set; } = new();

    public TitlePipelineConfig TitlePipeline { get; set; } = new();
    public TranscodeConfig Transcode { get; set; } = new();
    public ManifestConfig Manifest { get; set; } = new();
    public ServerConfig Server { get; set; } = new();

    public string BaseDir { get; private set; } = ".";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static NwzlConfig Load(string path)
    {
        string text = File.ReadAllText(path);
        var cfg = JsonSerializer.Deserialize<NwzlConfig>(text, JsonOpts)
                  ?? throw new InvalidDataException("empty config");
        if (cfg.Lanes is null || cfg.Lanes.Count == 0)
            throw new InvalidDataException("config needs at least one lane");
        foreach (var l in cfg.Lanes)
        {
            if (string.IsNullOrWhiteSpace(l.Name))
                throw new InvalidDataException("lane name required");
            if (string.IsNullOrWhiteSpace(l.Kind))
                throw new InvalidDataException($"lane {l.Name}: kind required");
        }
        cfg.BaseDir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        cfg.ApplyEnvironmentOverrides();
        return cfg;
    }

    public static NwzlConfig LoadOrCreate(string path)
    {
        if (!File.Exists(path))
        {
            var def = new NwzlConfig();
            string full = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full) ?? ".");
            Common.AtomicFile.WriteJson(full, def, new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
            def.BaseDir = Path.GetDirectoryName(full) ?? ".";
            def.ApplyEnvironmentOverrides();
            return def;
        }
        return Load(path);
    }

    public void ApplyEnvironmentOverrides()
    {
        string? proxy = Environment.GetEnvironmentVariable("NWZL_API_PROXY");
        if (!string.IsNullOrWhiteSpace(proxy)) ApiProxy = proxy.Trim();

        string? llmKey = Environment.GetEnvironmentVariable("NWZL_LLM_API_KEY")
                         ?? Environment.GetEnvironmentVariable("TITLE_API_KEY");
        if (!string.IsNullOrWhiteSpace(llmKey)) TitlePipeline.ApiKey = llmKey.Trim();

        string? llmBase = Environment.GetEnvironmentVariable("NWZL_LLM_BASE_URL")
                          ?? Environment.GetEnvironmentVariable("TITLE_API_BASE");
        if (!string.IsNullOrWhiteSpace(llmBase)) TitlePipeline.BaseUrl = llmBase.Trim();

        string? llmModel = Environment.GetEnvironmentVariable("NWZL_LLM_MODEL")
                           ?? Environment.GetEnvironmentVariable("TITLE_MODEL");
        if (!string.IsNullOrWhiteSpace(llmModel)) TitlePipeline.Model = llmModel.Trim();

        string? pfxPwd = Environment.GetEnvironmentVariable("NWZL_SERVER_PFX_PASSWORD");
        if (!string.IsNullOrWhiteSpace(pfxPwd)) Server.PfxPassword = pfxPwd;

        string? serverPin = Environment.GetEnvironmentVariable("NWZL_SERVER_PIN");
        if (!string.IsNullOrWhiteSpace(serverPin)) Server.Pin = serverPin.Trim();
    }

    public string Resolve(string relativeOrAbsolute)
        => string.IsNullOrEmpty(relativeOrAbsolute)
            ? BaseDir
            : (Path.IsPathRooted(relativeOrAbsolute) ? relativeOrAbsolute : Path.Combine(BaseDir, relativeOrAbsolute));

    public string ResolveOutDir() => Resolve(OutDir);
    public string ResolveLibraryRoot()
    {
        if (!string.IsNullOrWhiteSpace(LibraryRoot)) return Resolve(LibraryRoot);
        string outDir = ResolveOutDir();
        return Path.GetDirectoryName(outDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? outDir;
    }

    public string ResolveLinksFile() => Resolve(LinksFile);
    public string ResolveStateFile() => Resolve(StateFile);
    public string ResolveEventsFile() => Resolve(EventsFile);
    public string ResolveStatusFile() => Resolve(StatusFile);
    public string ResolveDuplicatesFile() => Resolve(DuplicatesFile);
    public string ResolveArchiveFile() => Resolve(ArchiveFile);
    public string ResolveArchiveCsvFile() => Resolve(ArchiveCsvFile);
    public string ResolveShareTimesFile() => Resolve(ShareTimesFile);
    public string ResolveStopFlagFile() => Path.Combine(BaseDir, "stop.flag");
    public string ResolveLockFile() => Path.Combine(BaseDir, "nwzl.lock");
}

public sealed class TitlePipelineConfig
{
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    /// <summary>Prefer NWZL_LLM_API_KEY env var rather than storing plaintext keys in JSON.</summary>
    public string ApiKey { get; set; } = "";
    public double Temperature { get; set; } = 0.4;
    /// <summary>Optional reasoning effort sent as "reasoning_effort" in the chat completions body (e.g. low / medium / high / none). Null or blank omits the field.</summary>
    public string? ReasoningEffort { get; set; }
    public int TimeoutSeconds { get; set; } = 180;
    public int Concurrency { get; set; } = 4;
    public int PromptVersion { get; set; } = 1;
    public int FrameCount { get; set; } = 12;
    public int FramesPerSheet { get; set; } = 3;
    public int MaxTitleLength { get; set; } = 40;
    public int MaxSummaryLength { get; set; } = 80;
    /// <summary>Automatically keep leading series/episode/extra prefixes (e.g. 第01期, 番外, EP01, S01E02) when renaming.</summary>
    public bool PreserveSeriesPrefixes { get; set; } = true;
    public bool EnableTags { get; set; } = false;
    public int MaxTags { get; set; } = 6;
    public string StateDir { get; set; } = "state/titles";
    public string RenameLogFile { get; set; } = "state/rename-log.json";
    public string SummariesFile { get; set; } = "data/summaries.json";
    public string? PromptFile { get; set; }
    public string SystemPrompt { get; set; } = "";
    public string UserPromptTemplate { get; set; } = "";
    public List<string> ExampleTitles { get; set; } = new();
    public List<string> SkipDirs { get; set; } = new() { "assets", "data", "tools", "state", "web" };
    public List<NamingRuleConfig> NamingRules { get; set; } = new();
    public Dictionary<string, string> ExtraHeaders { get; set; } = new();
}

public sealed class NamingRuleConfig
{
    public string Name { get; set; } = "";
    /// <summary>Regex matched against file stem (without extension).</summary>
    public string Pattern { get; set; } = "";
    /// <summary>Rule kind: ep | ep_preview | date | extra.</summary>
    public string Kind { get; set; } = "ep";
    public int EpisodeGroup { get; set; } = 1;
    public int MonthGroup { get; set; } = 1;
    public int DayGroup { get; set; } = 2;
    /// <summary>When true, mechanically prepend the matched prefix onto the final renamed filename.</summary>
    public bool PreservePrefix { get; set; } = false;
    /// <summary>
    /// Optional prefix template rendered when this rule matches the file stem (takes precedence over <see cref="PreservePrefix"/> when set).
    /// Supports {folder} / {src} (immediate parent directory name), {relFolder}, {match}, {ep}/{episode}, {year}/{y}, {month}/{m}, {day}/{d}, {group:N}, {groupN}, and numeric formats such as :00, :D2, or :02d.
    /// </summary>
    public string? PrefixFormat { get; set; }
}

public sealed class TranscodeConfig
{
    /// <summary>Video encoder acceleration mode: cpu | none | auto | nvenc | qsv | vaapi.</summary>
    public string HwAccel { get; set; } = "cpu";
    /// <summary>Optional default CRF / quality value override.</summary>
    public int? Crf { get; set; }
    /// <summary>Optional VAAPI render device path (defaults to /dev/dri/renderD128).</summary>
    public string? VaapiDevice { get; set; }
}

public sealed class ManifestConfig
{
    public string LibraryName { get; set; } = "拿我纸来";
    public string LibrarySubtitle { get; set; } = "NWZL";
    public string DataDir { get; set; } = "data";
    public int SpriteFrames { get; set; } = 32;
    public int SpriteCols { get; set; } = 8;
    public int ThumbnailWidth { get; set; } = 800;
    public int ThumbnailHeight { get; set; } = 450;
    public int SpriteWidth { get; set; } = 192;
    public int SpriteHeight { get; set; } = 108;
    public int Concurrency { get; set; } = 4;
    public List<string> SkipDirs { get; set; } = new() { "assets", "data", "tools", "state", "web" };
}

public sealed class ServerConfig
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 8080;
    public string WebRoot { get; set; } = "web";
    public string? HttpsPfxPath { get; set; }
    /// <summary>Prefer NWZL_SERVER_PFX_PASSWORD env var rather than storing passwords on disk.</summary>
    public string? PfxPassword { get; set; }
    public int MaxConcurrentRequests { get; set; } = 64;
    public bool AllowLan { get; set; } = false;
    /// <summary>Optional access PIN (prefer NWZL_SERVER_PIN env var). Empty disables PIN gate.</summary>
    public string? Pin { get; set; }
    /// <summary>PWA disguise preset: none | calculator | notes | reader.</summary>
    public string PwaDisguise { get; set; } = "none";
    /// <summary>Optional custom PWA display name overriding the disguise preset label.</summary>
    public string? PwaName { get; set; }
    /// <summary>Allow serving sibling .vtt/.srt subtitle files (converting .srt to WebVTT on the fly).</summary>
    public bool EnableSubtitles { get; set; } = true;
    public List<string> AllowedExtensions { get; set; } = new()
    {
        ".mp4", ".m4v", ".webm", ".mkv", ".mov", ".avi", ".flv", ".ts", ".wmv", ".mpg", ".mpeg", ".3gp",
    };
}

public sealed class ExternalResolverConfig
{
    public string Name { get; set; } = "";
    public string Executable { get; set; } = "";
    /// <summary>Command arguments passed via ProcessStartInfo.ArgumentList (never shell-interpolated). Supports {url} placeholder.</summary>
    public List<string> Args { get; set; } = new();
    /// <summary>URL prefixes routed to this resolver (case-insensitive). Empty matches only when explicitly selected.</summary>
    public List<string> UrlPrefixes { get; set; } = new();
    public int TimeoutSeconds { get; set; } = 30;
    public Dictionary<string, string> Env { get; set; } = new();
    public bool Enabled { get; set; } = true;
}
