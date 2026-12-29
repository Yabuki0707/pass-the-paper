using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Nwzl.Core.Common;
using Nwzl.Core.Config;

namespace Nwzl.Core.Media;

/// <summary>Structured progress event emitted by <see cref="Transcoder"/>.</summary>
public sealed record TranscodeProgressEvent(
    string Type,
    string Timestamp,
    string? File = null,
    string? Output = null,
    string? Reason = null,
    string? Message = null,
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

/// <summary>Per-video planning or transcode outcome DTO.</summary>
public sealed record TranscodeItemResult(
    string SourceRelativePath,
    string SourcePath,
    string OutputPath,
    string SourceVCodec,
    string SourceACodec,
    int SourceWidth,
    int SourceHeight,
    double SourceDuration,
    long SourceSize,
    string Status,
    string Reason,
    long OutputSize = 0,
    string? BackupPath = null,
    string? Error = null,
    IReadOnlyList<string>? PlannedArgs = null,
    string? VideoEncoder = null);

/// <summary>Execution options for <see cref="Transcoder"/>.</summary>
public sealed class TranscoderOptions
{
    public string LibraryRoot { get; set; } = "";
    public string? OutDir { get; set; }
    public string? FfmpegDir { get; set; }
    public bool OnlyIncompatible { get; set; } = true;
    public bool DryRun { get; set; } = true;
    public bool Replace { get; set; } = false;
    public int Crf { get; set; } = 23;
    public int MaxHeight { get; set; } = 0;
    public string AudioBitrate { get; set; } = "128k";
    public string HwAccel { get; set; } = "cpu";
    public string? VaapiDevice { get; set; }
    public int Concurrency { get; set; } = 1;
    public string? OnlyFilter { get; set; }
    public int? Limit { get; set; }
    public string? ReportFile { get; set; }
    public int ProbeTimeoutSeconds { get; set; } = 30;
    public int EncodeTimeoutSeconds { get; set; } = 3600;
    public List<string> SkipDirs { get; set; } = new() { "assets", "data", "tools", "state", "web" };
    public List<string> AllowedExtensions { get; set; } = new()
    {
        ".mp4", ".m4v", ".webm", ".mkv", ".mov", ".avi", ".flv", ".ts", ".wmv", ".mpg", ".mpeg", ".3gp",
    };
    public Action<TranscodeProgressEvent>? OnProgress { get; set; }

    /// <summary>Optional test seam replacing ffprobe metadata probing.</summary>
    public Func<string, CancellationToken, Task<MediaProbeInfo?>>? MediaProber { get; set; }

    /// <summary>Optional test seam replacing ffmpeg execution (inputPath, tempOutputPath, args, ct).</summary>
    public Func<string, string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>>? Encoder { get; set; }

    /// <summary>Optional test seam replacing <c>ffmpeg -hide_banner -encoders</c> discovery.</summary>
    public Func<string, CancellationToken, Task<IReadOnlySet<string>>>? EncoderListProvider { get; set; }

    public static TranscoderOptions FromConfig(NwzlConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        return new TranscoderOptions
        {
            LibraryRoot = cfg.ResolveLibraryRoot(),
            FfmpegDir = string.IsNullOrWhiteSpace(cfg.FfmpegDir) ? null : cfg.Resolve(cfg.FfmpegDir),
            Crf = cfg.Transcode.Crf ?? 23,
            HwAccel = string.IsNullOrWhiteSpace(cfg.Transcode.HwAccel) ? "cpu" : cfg.Transcode.HwAccel,
            VaapiDevice = cfg.Transcode.VaapiDevice,
            SkipDirs = new List<string>(cfg.Manifest.SkipDirs),
            AllowedExtensions = new List<string>(cfg.Server.AllowedExtensions),
        };
    }
}

/// <summary>Summary returned by <see cref="Transcoder.RunAsync"/>.</summary>
public sealed class TranscodeResult
{
    public int Scanned { get; init; }
    public int Matched { get; init; }
    public int Planned { get; init; }
    public int Transcoded { get; init; }
    public int Skipped { get; init; }
    public int Failed { get; init; }
    public bool DryRun { get; init; }
    public string? SelectedEncoder { get; init; }
    public string? ReportPath { get; init; }
    public IReadOnlyList<TranscodeItemResult> Items { get; init; } = Array.Empty<TranscodeItemResult>();
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Safe H.264/AAC MP4 transcoder for browser-incompatible videos.
/// Defaults to <see cref="TranscoderOptions.DryRun"/> = <c>true</c>. When transcoding, writes to a temp file,
/// verifies output with <c>ffprobe</c> (duration &gt; 0 and H.264 codec), then atomically promotes it.
/// In replace mode, the original is moved to a <c>.bak</c> backup and is never deleted on failure.
/// </summary>
public static class Transcoder
{
    private static readonly JsonSerializerOptions JsonlOpts = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task<TranscodeResult> RunAsync(
        TranscoderOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.LibraryRoot))
            throw new ArgumentException("LibraryRoot is required.", nameof(options));

        string rootFull = Path.GetFullPath(options.LibraryRoot);
        string? outRoot = !options.Replace && !string.IsNullOrWhiteSpace(options.OutDir)
            ? Path.GetFullPath(options.OutDir)
            : null;

        string? ffprobePath = options.MediaProber is null
            ? FfmpegLocator.FindTool("ffprobe", options.FfmpegDir)
            : null;
        string? ffmpegPath = options.Encoder is null && !options.DryRun
            ? FfmpegLocator.FindTool("ffmpeg", options.FfmpegDir)
            : null;

        if (!options.DryRun && options.Encoder is null && string.IsNullOrEmpty(ffmpegPath))
            throw new InvalidOperationException("ffmpeg not found; configure FfmpegDir or install ffmpeg.");
        if (options.MediaProber is null && string.IsNullOrEmpty(ffprobePath))
            throw new InvalidOperationException("ffprobe not found; configure FfmpegDir or install ffmpeg.");

        if (ffmpegPath is null && options.EncoderListProvider is null)
            ffmpegPath = FfmpegLocator.FindTool("ffmpeg", options.FfmpegDir);

        string selectedEncoder = await ResolveVideoEncoderAsync(options, ffmpegPath, ct).ConfigureAwait(false);

        var errors = new List<string>();
        var errorLock = new object();

        var scannedFiles = ScanVideos(rootFull, outRoot, options);
        if (!string.IsNullOrWhiteSpace(options.OnlyFilter))
        {
            string filter = options.OnlyFilter.Trim();
            scannedFiles = scannedFiles
                .Where(x => x.RelativePath.Contains(filter, StringComparison.OrdinalIgnoreCase)
                            || x.FileName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        Emit(options, new TranscodeProgressEvent(
            "scan",
            UtcNowIso(),
            Message: $"Scanned {scannedFiles.Count} video file(s).",
            Total: scannedFiles.Count));

        var results = new List<TranscodeItemResult>();
        var toEncode = new List<(string FullPath, string RelativePath, long Size, MediaProbeInfo Probe, string OutputPath, string Reason)>();
        int skipped = 0;
        int failed = 0;

        foreach (var file in scannedFiles)
        {
            ct.ThrowIfCancellationRequested();
            long size;
            try
            {
                size = new FileInfo(file.FullPath).Length;
            }
            catch (Exception ex)
            {
                failed++;
                string msg = $"Stat failed ({file.RelativePath}): {ex.Message}";
                lock (errorLock) errors.Add(msg);
                results.Add(new TranscodeItemResult(
                    file.RelativePath, file.FullPath, "", "", "", 0, 0, 0, 0,
                    "failed", "stat_failed", Error: ex.Message));
                continue;
            }

            MediaProbeInfo? probe;
            try
            {
                probe = await ProbeMediaAsync(file.FullPath, ffprobePath, options, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                probe = null;
                lock (errorLock) errors.Add($"Probe failed ({file.RelativePath}): {ex.Message}");
            }

            if (probe is null)
            {
                failed++;
                results.Add(new TranscodeItemResult(
                    file.RelativePath, file.FullPath, "", "", "", 0, 0, 0, size,
                    "failed", "probe_failed", Error: "Media probe failed."));
                continue;
            }

            var (shouldTranscode, reason) = ShouldTranscode(file.FullPath, probe, options.OnlyIncompatible, options.MaxHeight);
            if (!shouldTranscode)
            {
                skipped++;
                results.Add(new TranscodeItemResult(
                    file.RelativePath, file.FullPath, "", probe.VCodec, probe.ACodec,
                    probe.Width, probe.Height, probe.Duration, size,
                    "skipped", reason));
                continue;
            }

            string outputPath = ComputeOutputPath(file.FullPath, file.RelativePath, outRoot, options.Replace);
            toEncode.Add((file.FullPath, file.RelativePath, size, probe, outputPath, reason));
        }

        int matched = toEncode.Count;
        if (options.Limit is > 0 && toEncode.Count > options.Limit.Value)
            toEncode = toEncode.Take(options.Limit.Value).ToList();

        int planned = 0;
        int transcoded = 0;

        if (options.DryRun)
        {
            foreach (var item in toEncode)
            {
                var args = BuildFfmpegArgs(item.FullPath, item.OutputPath, item.Probe.Height, options, selectedEncoder);
                planned++;
                var r = new TranscodeItemResult(
                    item.RelativePath,
                    item.FullPath,
                    item.OutputPath,
                    item.Probe.VCodec,
                    item.Probe.ACodec,
                    item.Probe.Width,
                    item.Probe.Height,
                    item.Probe.Duration,
                    item.Size,
                    "planned",
                    item.Reason,
                    PlannedArgs: args,
                    VideoEncoder: selectedEncoder);
                results.Add(r);
                Emit(options, new TranscodeProgressEvent(
                    "plan",
                    UtcNowIso(),
                    File: item.RelativePath,
                    Output: item.OutputPath,
                    Reason: item.Reason,
                    Done: planned,
                    Total: toEncode.Count));
            }
        }
        else if (toEncode.Count > 0)
        {
            int concurrency = Math.Clamp(options.Concurrency, 1, 16);
            using var gate = new SemaphoreSlim(concurrency, concurrency);
            var resultsLock = new object();
            int doneCounter = 0;
            int totalToRun = toEncode.Count;

            var tasks = toEncode.Select(async item =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    Emit(options, new TranscodeProgressEvent(
                        "start",
                        UtcNowIso(),
                        File: item.RelativePath,
                        Output: item.OutputPath,
                        Reason: item.Reason,
                        Done: Volatile.Read(ref doneCounter),
                        Total: totalToRun));

                    var outcome = await TranscodeOneAsync(item, ffmpegPath, ffprobePath, options, selectedEncoder, ct).ConfigureAwait(false);
                    lock (resultsLock) results.Add(outcome);

                    if (outcome.Status == "transcoded")
                    {
                        Interlocked.Increment(ref transcoded);
                        int doneNow = Interlocked.Increment(ref doneCounter);
                        Emit(options, new TranscodeProgressEvent(
                            "transcoded",
                            UtcNowIso(),
                            File: item.RelativePath,
                            Output: item.OutputPath,
                            Message: outcome.BackupPath is null ? "Transcoded." : $"Transcoded (backup: {Path.GetFileName(outcome.BackupPath)}).",
                            Done: doneNow,
                            Total: totalToRun));
                    }
                    else
                    {
                        Interlocked.Increment(ref failed);
                        if (!string.IsNullOrEmpty(outcome.Error))
                            lock (errorLock) errors.Add($"{item.RelativePath}: {outcome.Error}");
                        int doneNow = Interlocked.Increment(ref doneCounter);
                        Emit(options, new TranscodeProgressEvent(
                            "failed",
                            UtcNowIso(),
                            File: item.RelativePath,
                            Output: item.OutputPath,
                            Message: outcome.Error,
                            Done: doneNow,
                            Total: totalToRun));
                    }
                }
                finally
                {
                    gate.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        var orderedItems = results
            .OrderBy(r => r.SourceRelativePath, StringComparer.Ordinal)
            .ToList();

        string? reportPath = null;
        if (!options.DryRun && !string.IsNullOrWhiteSpace(options.ReportFile))
        {
            reportPath = Path.GetFullPath(options.ReportFile);
            var sb = new StringBuilder();
            foreach (var item in orderedItems)
                sb.AppendLine(JsonSerializer.Serialize(item, JsonlOpts));
            AtomicFile.WriteAllText(reportPath, sb.ToString());
        }

        Emit(options, new TranscodeProgressEvent(
            "done",
            UtcNowIso(),
            Message: $"Done: scanned={scannedFiles.Count}, matched={matched}, planned={planned}, transcoded={transcoded}, skipped={skipped}, failed={failed}, dryRun={options.DryRun}."));

        return new TranscodeResult
        {
            Scanned = scannedFiles.Count,
            Matched = matched,
            Planned = planned,
            Transcoded = transcoded,
            Skipped = skipped,
            Failed = failed,
            DryRun = options.DryRun,
            SelectedEncoder = selectedEncoder,
            ReportPath = reportPath,
            Items = orderedItems,
            Errors = errors,
        };
    }

    /// <summary>Evaluates whether a video should be transcoded given codec compatibility, container, and optional height cap.</summary>
    public static (bool ShouldTranscode, string Reason) ShouldTranscode(
        string filePath,
        MediaProbeInfo probe,
        bool onlyIncompatible = true,
        int maxHeight = 0)
    {
        ArgumentNullException.ThrowIfNull(probe);
        var (compat, warning) = ManifestBuilder.EvaluateBrowserCompatibility(probe.VCodec);
        if (!compat)
            return (true, warning ?? $"Incompatible video codec '{probe.VCodec}'.");

        if (!onlyIncompatible)
        {
            string ext = Path.GetExtension(filePath ?? "");
            if (!ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                return (true, $"Non-MP4 container '{ext}'.");
            if (maxHeight > 0 && probe.Height > maxHeight)
                return (true, $"Source height {probe.Height}p exceeds max height {maxHeight}p.");
        }

        return (false, "already_compatible");
    }

    private static readonly Regex EncoderLineRegex = new(
        @"^\s*[VAS\.][F\.][S\.][X\.][B\.][D\.]\s+([a-z0-9_]+)(?:\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(200));

    /// <summary>
    /// Resolves the H.264 video encoder according to <see cref="TranscoderOptions.HwAccel"/>.
    /// Does not invoke ffmpeg for CPU mode. Falls back to <c>libx264</c> if hardware encoder probing fails or is unavailable.
    /// </summary>
    public static async Task<string> ResolveVideoEncoderAsync(
        TranscoderOptions options,
        string? ffmpegPath = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        string hw = (options.HwAccel ?? "").Trim().ToLowerInvariant();
        if (hw is "" or "cpu" or "none" or "x264" or "libx264")
            return "libx264";

        if (hw is not ("auto" or "nvenc" or "qsv" or "vaapi"))
            throw new ArgumentException(
                $"Unsupported HwAccel value '{options.HwAccel}'. Expected one of: cpu, none, auto, nvenc, qsv, vaapi.",
                nameof(options));

        IReadOnlySet<string> available;
        try
        {
            if (options.EncoderListProvider is not null)
            {
                available = await options.EncoderListProvider(ffmpegPath ?? "ffmpeg", ct).ConfigureAwait(false);
            }
            else if (!string.IsNullOrEmpty(ffmpegPath))
            {
                available = await ProbeAvailableEncodersAsync(ffmpegPath, ct).ConfigureAwait(false);
            }
            else
            {
                return "libx264";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return "libx264";
        }

        if (available is null || available.Count == 0)
            return "libx264";

        static bool Has(IReadOnlySet<string> set, string name)
            => set.Contains(name) || set.Any(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));

        return hw switch
        {
            "auto" => Has(available, "h264_nvenc") ? "h264_nvenc"
                : Has(available, "h264_qsv") ? "h264_qsv"
                : Has(available, "h264_vaapi") ? "h264_vaapi"
                : "libx264",
            "nvenc" => Has(available, "h264_nvenc") ? "h264_nvenc" : "libx264",
            "qsv" => Has(available, "h264_qsv") ? "h264_qsv" : "libx264",
            "vaapi" => Has(available, "h264_vaapi") ? "h264_vaapi" : "libx264",
            _ => "libx264",
        };
    }

    /// <summary>Parses encoder names from <c>ffmpeg -hide_banner -encoders</c> output.</summary>
    public static IReadOnlySet<string> ParseAvailableEncoders(string output)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(output)) return set;

        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var m = EncoderLineRegex.Match(line);
            if (m.Success)
                set.Add(m.Groups[1].Value);
        }
        return set;
    }

    private static async Task<IReadOnlySet<string>> ProbeAvailableEncodersAsync(
        string ffmpegPath,
        CancellationToken ct)
    {
        var res = await ProcessProbe.RunCaptureAsync(
            ffmpegPath,
            new[] { "-hide_banner", "-encoders" },
            TimeSpan.FromSeconds(15),
            ct).ConfigureAwait(false);
        if (res.ExitCode != 0)
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return ParseAvailableEncoders(res.StdOut);
    }

    /// <summary>Builds ffmpeg arguments for H.264/yuv420p/AAC faststart MP4 transcoding using <c>libx264</c>.</summary>
    public static IReadOnlyList<string> BuildFfmpegArgs(
        string inputPath,
        string outputPath,
        int sourceHeight,
        TranscoderOptions options)
        => BuildFfmpegArgs(inputPath, outputPath, sourceHeight, options, "libx264");

    /// <summary>Builds ffmpeg arguments for H.264/AAC faststart MP4 transcoding with the specified encoder.</summary>
    public static IReadOnlyList<string> BuildFfmpegArgs(
        string inputPath,
        string outputPath,
        int sourceHeight,
        TranscoderOptions options,
        string videoEncoder)
    {
        ArgumentNullException.ThrowIfNull(options);
        int crf = Math.Clamp(options.Crf, 0, 51);
        string crfStr = crf.ToString(CultureInfo.InvariantCulture);
        string audioBitrate = string.IsNullOrWhiteSpace(options.AudioBitrate) ? "128k" : options.AudioBitrate.Trim();
        string encoder = string.IsNullOrWhiteSpace(videoEncoder) ? "libx264" : videoEncoder.Trim().ToLowerInvariant();
        bool needScale = options.MaxHeight > 0 && sourceHeight > options.MaxHeight;

        var args = new List<string>(24)
        {
            "-v", "error",
            "-y",
        };

        if (encoder == "h264_vaapi")
        {
            string device = string.IsNullOrWhiteSpace(options.VaapiDevice)
                ? "/dev/dri/renderD128"
                : options.VaapiDevice.Trim();
            args.Add("-vaapi_device");
            args.Add(device);
        }

        args.Add("-i");
        args.Add(inputPath);

        if (encoder == "h264_vaapi")
        {
            string vf = needScale
                ? $"scale=-2:{options.MaxHeight},format=nv12,hwupload"
                : "format=nv12,hwupload";
            args.Add("-vf");
            args.Add(vf);
        }
        else if (needScale)
        {
            args.Add("-vf");
            args.Add($"scale=-2:{options.MaxHeight}");
        }

        switch (encoder)
        {
            case "h264_nvenc":
                args.Add("-c:v");
                args.Add("h264_nvenc");
                args.Add("-pix_fmt");
                args.Add("yuv420p");
                args.Add("-preset");
                args.Add("p4");
                args.Add("-rc");
                args.Add("vbr");
                args.Add("-cq");
                args.Add(crfStr);
                break;

            case "h264_qsv":
                args.Add("-c:v");
                args.Add("h264_qsv");
                args.Add("-pix_fmt");
                args.Add("nv12");
                args.Add("-global_quality");
                args.Add(crfStr);
                break;

            case "h264_vaapi":
                args.Add("-c:v");
                args.Add("h264_vaapi");
                args.Add("-qp");
                args.Add(crfStr);
                break;

            default:
                args.Add("-c:v");
                args.Add("libx264");
                args.Add("-pix_fmt");
                args.Add("yuv420p");
                args.Add("-crf");
                args.Add(crfStr);
                args.Add("-preset");
                args.Add("medium");
                break;
        }

        args.Add("-c:a");
        args.Add("aac");
        args.Add("-b:a");
        args.Add(audioBitrate);
        args.Add("-movflags");
        args.Add("+faststart");
        args.Add(outputPath);

        return args;
    }

    private static async Task<TranscodeItemResult> TranscodeOneAsync(
        (string FullPath, string RelativePath, long Size, MediaProbeInfo Probe, string OutputPath, string Reason) item,
        string? ffmpegPath,
        string? ffprobePath,
        TranscoderOptions options,
        string selectedEncoder,
        CancellationToken ct)
    {
        string targetDir = Path.GetDirectoryName(item.OutputPath) ?? Path.GetDirectoryName(item.FullPath)!;
        Directory.CreateDirectory(targetDir);

        string stem = Path.GetFileNameWithoutExtension(item.OutputPath);
        string tempOut = Path.Combine(targetDir, $".{stem}.{Guid.NewGuid():N}.nwzl_tmp.mp4");
        string activeEncoder = string.IsNullOrWhiteSpace(selectedEncoder) ? "libx264" : selectedEncoder;
        var args = BuildFfmpegArgs(item.FullPath, tempOut, item.Probe.Height, options, activeEncoder);

        try
        {
            // Refuse to silently overwrite an unrelated existing file when replacing a non-mp4 source.
            bool samePath = PathsEqual(item.FullPath, item.OutputPath);
            if (options.Replace && !samePath && File.Exists(item.OutputPath))
            {
                return new TranscodeItemResult(
                    item.RelativePath, item.FullPath, item.OutputPath,
                    item.Probe.VCodec, item.Probe.ACodec, item.Probe.Width, item.Probe.Height,
                    item.Probe.Duration, item.Size, "failed", item.Reason,
                    Error: $"Target already exists and would be overwritten: {item.OutputPath}",
                    PlannedArgs: args, VideoEncoder: activeEncoder);
            }

            FileInfo tempInfo;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                args = BuildFfmpegArgs(item.FullPath, tempOut, item.Probe.Height, options, activeEncoder);

                ProcessResult encRes;
                try
                {
                    if (options.Encoder is not null)
                    {
                        encRes = await options.Encoder(item.FullPath, tempOut, args, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        var timeout = TimeSpan.FromSeconds(Math.Clamp(options.EncodeTimeoutSeconds, 30, 86400));
                        encRes = await ProcessProbe.RunCaptureAsync(ffmpegPath!, args, timeout, ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (!string.Equals(activeEncoder, "libx264", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteTempFile(tempOut);
                    Emit(options, new TranscodeProgressEvent(
                        "fallback",
                        UtcNowIso(),
                        File: item.RelativePath,
                        Output: item.OutputPath,
                        Reason: activeEncoder,
                        Message: $"Encoder '{activeEncoder}' failed ({ex.Message}); retrying with libx264."));
                    activeEncoder = "libx264";
                    continue;
                }

                string? attemptError = null;
                tempInfo = new FileInfo(tempOut);
                if (encRes.TimedOut || encRes.ExitCode != 0)
                {
                    attemptError = encRes.TimedOut
                        ? "ffmpeg timed out."
                        : $"ffmpeg exited with code {encRes.ExitCode}: {encRes.StdErr.Trim()}";
                }
                else if (!tempInfo.Exists || tempInfo.Length <= 0)
                {
                    attemptError = "ffmpeg produced an empty or missing output file.";
                }
                else
                {
                    var verified = await ProbeMediaAsync(tempOut, ffprobePath, options, ct).ConfigureAwait(false);
                    if (verified is null || verified.Duration <= 0 || !string.Equals(verified.VCodec, "h264", StringComparison.OrdinalIgnoreCase))
                    {
                        string actual = verified is null ? "probe_failed" : $"duration={verified.Duration},vcodec={verified.VCodec}";
                        attemptError = $"Output verification failed ({actual}).";
                    }
                }

                if (attemptError is null)
                    break;

                if (!string.Equals(activeEncoder, "libx264", StringComparison.OrdinalIgnoreCase) && !ct.IsCancellationRequested)
                {
                    TryDeleteTempFile(tempOut);
                    Emit(options, new TranscodeProgressEvent(
                        "fallback",
                        UtcNowIso(),
                        File: item.RelativePath,
                        Output: item.OutputPath,
                        Reason: activeEncoder,
                        Message: $"Encoder '{activeEncoder}' failed ({attemptError}); retrying with libx264."));
                    activeEncoder = "libx264";
                    continue;
                }

                return new TranscodeItemResult(
                    item.RelativePath, item.FullPath, item.OutputPath,
                    item.Probe.VCodec, item.Probe.ACodec, item.Probe.Width, item.Probe.Height,
                    item.Probe.Duration, item.Size, "failed", item.Reason,
                    Error: attemptError, PlannedArgs: args, VideoEncoder: activeEncoder);
            }

            long outputSize = tempInfo.Length;
            string? backupPath = null;

            if (options.Replace)
            {
                backupPath = PickUniqueBackupPath(item.FullPath);
                if (samePath)
                {
                    File.Move(item.FullPath, backupPath);
                    try
                    {
                        File.Move(tempOut, item.OutputPath, overwrite: false);
                    }
                    catch
                    {
                        // Roll back original immediately if promoting temp output fails.
                        if (!File.Exists(item.FullPath) && File.Exists(backupPath))
                            File.Move(backupPath, item.FullPath);
                        throw;
                    }
                }
                else
                {
                    File.Move(tempOut, item.OutputPath, overwrite: false);
                    File.Move(item.FullPath, backupPath);
                }
            }
            else
            {
                if (samePath)
                    throw new InvalidOperationException("Refusing to overwrite source file when Replace is false.");
                File.Move(tempOut, item.OutputPath, overwrite: true);
            }

            return new TranscodeItemResult(
                item.RelativePath, item.FullPath, item.OutputPath,
                item.Probe.VCodec, item.Probe.ACodec, item.Probe.Width, item.Probe.Height,
                item.Probe.Duration, item.Size, "transcoded", item.Reason,
                OutputSize: outputSize, BackupPath: backupPath, PlannedArgs: args, VideoEncoder: activeEncoder);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new TranscodeItemResult(
                item.RelativePath, item.FullPath, item.OutputPath,
                item.Probe.VCodec, item.Probe.ACodec, item.Probe.Width, item.Probe.Height,
                item.Probe.Duration, item.Size, "failed", item.Reason,
                Error: ex.Message, PlannedArgs: args, VideoEncoder: activeEncoder);
        }
        finally
        {
            TryDeleteTempFile(tempOut);
        }
    }

    private static string ComputeOutputPath(string fullPath, string relativePath, string? outRoot, bool replace)
    {
        string stem = Path.GetFileNameWithoutExtension(fullPath);
        if (replace)
        {
            string dir = Path.GetDirectoryName(fullPath)!;
            return Path.Combine(dir, stem + ".mp4");
        }

        if (!string.IsNullOrWhiteSpace(outRoot))
        {
            string normRel = ContentFingerprint.NormalizeRelativePath(relativePath);
            int slash = normRel.LastIndexOf('/');
            string dirRel = slash >= 0 ? normRel[..slash].Replace('/', Path.DirectorySeparatorChar) : "";
            string targetDir = string.IsNullOrEmpty(dirRel) ? outRoot : Path.Combine(outRoot, dirRel);
            return Path.Combine(targetDir, stem + ".mp4");
        }

        string sourceDir = Path.GetDirectoryName(fullPath)!;
        string sourceExt = Path.GetExtension(fullPath);
        if (sourceExt.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(sourceDir, stem + ".h264.mp4");

        string mp4Candidate = Path.Combine(sourceDir, stem + ".mp4");
        return File.Exists(mp4Candidate)
            ? Path.Combine(sourceDir, stem + ".h264.mp4")
            : mp4Candidate;
    }

    private static string PickUniqueBackupPath(string sourcePath)
    {
        string candidate = sourcePath + ".bak";
        if (!File.Exists(candidate)) return candidate;
        int n = 1;
        while (File.Exists($"{sourcePath}.bak.{n}"))
            n++;
        return $"{sourcePath}.bak.{n}";
    }

    private static async Task<MediaProbeInfo?> ProbeMediaAsync(
        string videoPath,
        string? ffprobePath,
        TranscoderOptions options,
        CancellationToken ct)
    {
        if (options.MediaProber is not null)
            return await options.MediaProber(videoPath, ct).ConfigureAwait(false);

        if (string.IsNullOrEmpty(ffprobePath))
            return null;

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
        if (root.TryGetProperty("format", out var fmt) && fmt.ValueKind == JsonValueKind.Object)
        {
            duration = TryGetDouble(fmt, "duration");
            bitrate = TryGetInt64(fmt, "bit_rate");
        }

        int width = 0, height = 0;
        string vcodec = "", acodec = "";
        double fps = 0;

        if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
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

        return new MediaProbeInfo(Math.Round(duration, 3), width, height, vcodec, acodec, Math.Round(fps, 3), bitrate);
    }

    private static List<(string FullPath, string RelativePath, string FileName)> ScanVideos(
        string rootFull,
        string? outRoot,
        TranscoderOptions options)
    {
        var result = new List<(string, string, string)>();
        if (!Directory.Exists(rootFull)) return result;

        var skipSet = new HashSet<string>(options.SkipDirs ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        var extSet = new HashSet<string>(
            (options.AllowedExtensions ?? new List<string>()).Select(e => e.StartsWith('.') ? e : "." + e),
            StringComparer.OrdinalIgnoreCase);
        StringComparison cmp = GetPathComparison();
        string? outRootNorm = outRoot?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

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
                if (outRootNorm is not null
                    && string.Equals(Path.GetFullPath(sub).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), outRootNorm, cmp))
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
                if (name.Contains(".nwzl_tmp.", StringComparison.OrdinalIgnoreCase)) continue;
                if (File.Exists(file + ".dlstate.json")) continue;
                if (!extSet.Contains(Path.GetExtension(name))) continue;

                string rel = ContentFingerprint.NormalizeRelativePath(Path.GetRelativePath(rootFull, file));
                result.Add((file, rel, name));
            }
        }

        result.Sort((a, b) => string.CompareOrdinal(a.Item2, b.Item2));
        return result;
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
        catch
        {
            // Best-effort cleanup of abandoned temp encode output only (never source video).
        }
    }

    private static void Emit(TranscoderOptions options, TranscodeProgressEvent evt)
    {
        try { options.OnProgress?.Invoke(evt); }
        catch { /* Progress listeners must not disrupt transcoding. */ }
    }

    private static bool PathsEqual(string a, string b)
        => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), GetPathComparison());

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

    private static string? TryGetString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static long TryGetInt64(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el)) return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v)) return v;
        if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long sv)) return sv;
        return 0;
    }

    private static double TryGetDouble(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el)) return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double v)) return v;
        if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sv)) return sv;
        return 0;
    }

    private static string UtcNowIso() => DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);

    private static StringComparison GetPathComparison()
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
