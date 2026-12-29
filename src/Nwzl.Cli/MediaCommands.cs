using Nwzl.Core.Common;
using Nwzl.Core.Config;
using Nwzl.Core.Media;
using Nwzl.Core.Server;

namespace Nwzl.Cli;

public static class MediaCommands
{
    public static async Task<int> RunArchiveAsync(string cfgPath, CliArgs cli)
    {
        var cfg = NwzlConfig.Load(cfgPath);
        string sub = cli.GetSubcommand("build");
        if (sub != "build")
        {
            string msg = $"unknown archive subcommand: {sub}";
            if (cli.Json) Program.EmitJson(JsonEnvelope<object>.Failure("archive", ExitCodes.ConfigError, msg, "unknown_subcommand"), cli.Compact);
            else Console.Error.WriteLine($"ERROR: {msg}");
            return ExitCodes.ConfigError;
        }

        var opts = ArchiveBuildOptions.FromConfig(cfg);
        var result = await ArchiveBuilder.BuildAsync(opts).ConfigureAwait(false);
        int exitCode = result.Missing > 0 ? ExitCodes.PartialFailure : ExitCodes.Ok;
        string summary = $"total={result.Total} downloaded={result.Downloaded} skipped_duplicate={result.SkippedDuplicate} missing={result.Missing}";

        if (cli.Json)
        {
            var data = new
            {
                result.ShareId,
                result.Total,
                result.Downloaded,
                result.SkippedDuplicate,
                result.Missing,
                result.JsonPath,
                result.CsvPath,
            };
            var env = exitCode == ExitCodes.Ok
                ? JsonEnvelope<object>.Success("archive build", data, summary)
                : JsonEnvelope<object>.Failure("archive build", exitCode, summary, "archive_missing_files", data, summary);
            Program.EmitJson(env, cli.Compact);
        }
        else
        {
            Console.WriteLine($"archive: {summary}");
            Console.WriteLine($"  json: {result.JsonPath}");
            Console.WriteLine($"  csv:  {result.CsvPath}");
        }
        return exitCode;
    }

    public static async Task<int> RunTitleAsync(string cfgPath, CliArgs cli)
    {
        var cfg = NwzlConfig.Load(cfgPath);
        string sub = cli.GetSubcommand("run");
        bool dryRun = cli.HasFlag("dry-run");
        bool applyOnly = cli.HasFlag("apply-only") || sub == "apply";
        bool previewLlm = cli.HasFlag("preview-llm");
        bool force = cli.HasFlag("force");

        if (sub == "status")
        {
            var opts = TitlePipelineOptions.FromConfig(cfg);
            opts.ApplyOnly = true;
            opts.DryRun = true;
            opts.OnlyFilter = cli.GetString("only");
            var status = await TitlePipeline.RunAsync(opts).ConfigureAwait(false);
            var data = new { status.Scanned, status.Cached, pending = status.Pending, status.SummariesPath, status.Errors };
            if (cli.Json)
                Program.EmitJson(JsonEnvelope<object>.Success("title status", data, $"scanned={status.Scanned} cached={status.Cached} pending={data.pending}"), cli.Compact);
            else
                Console.WriteLine($"title status: scanned={status.Scanned} cached={status.Cached} pending={data.pending}");
            return ExitCodes.Ok;
        }

        if (sub == "undo")
        {
            var undoOpts = TitleUndoOptions.FromConfig(cfg);
            if (cli.GetString("log") is string logPath) undoOpts.RenameLogFile = Path.GetFullPath(logPath);
            if (cli.GetString("batch") is string batch) undoOpts.BatchId = batch;
            if (cli.GetInt("last") is int last) undoOpts.LastCount = last;
            if (cli.HasFlag("all")) undoOpts.All = true;
            bool apply = cli.HasFlag("apply") || cli.HasFlag("execute");
            undoOpts.Apply = apply && !cli.HasFlag("dry-run");
            undoOpts.DryRun = !undoOpts.Apply;

            var undoRes = await TitlePipeline.UndoAsync(undoOpts).ConfigureAwait(false);
            int undoExit = undoRes.FailedCount > 0 ? ExitCodes.PartialFailure : ExitCodes.Ok;
            string undoSummary = $"candidates={undoRes.TotalCandidates} reverted={undoRes.RevertedCount} skipped={undoRes.SkippedCount} failed={undoRes.FailedCount} dryRun={undoRes.DryRun}";

            if (cli.Json)
            {
                var env = undoExit == ExitCodes.Ok
                    ? JsonEnvelope<TitleUndoResult>.Success("title undo", undoRes, undoSummary)
                    : JsonEnvelope<TitleUndoResult>.Failure("title undo", undoExit, undoSummary, "partial_failure", undoRes, undoSummary);
                Program.EmitJson(env, cli.Compact);
            }
            else
            {
                Console.WriteLine($"title undo: {undoSummary}");
                if (undoOpts.DryRun && undoRes.Items.Any(i => i.Status == "would_revert"))
                    Console.WriteLine("  (dry-run only; pass --apply to revert renames on disk)");
                foreach (var e in undoRes.Errors.Take(10)) Console.Error.WriteLine($"  err: {e}");
            }
            return undoExit;
        }

        if (sub is not ("run" or "apply"))
        {
            string msg = $"unknown title subcommand: {sub}";
            if (cli.Json) Program.EmitJson(JsonEnvelope<object>.Failure("title", ExitCodes.ConfigError, msg, "unknown_subcommand"), cli.Compact);
            else Console.Error.WriteLine($"ERROR: {msg}");
            return ExitCodes.ConfigError;
        }

        // Safe-by-default: --dry-run does NOT spend LLM tokens unless --preview-llm is explicitly set.
        if (dryRun && !applyOnly && !previewLlm)
        {
            var previewOpts = TitlePipelineOptions.FromConfig(cfg);
            previewOpts.ApplyOnly = true;
            previewOpts.DryRun = true;
            previewOpts.Force = force;
            previewOpts.OnlyFilter = cli.GetString("only");
            previewOpts.Limit = cli.GetInt("limit");
            var preview = await TitlePipeline.RunAsync(previewOpts).ConfigureAwait(false);
            var data = new
            {
                dryRun = true,
                llmSkipped = true,
                preview.Scanned,
                preview.Cached,
                wouldProcessWithLlm = preview.Pending,
                preview.DryRunItems,
            };
            if (cli.Json)
                Program.EmitJson(JsonEnvelope<object>.Success("title run", data, $"dry-run: cached={preview.Cached} wouldCallLlm={data.wouldProcessWithLlm}"), cli.Compact);
            else
                Console.WriteLine($"title dry-run: scanned={preview.Scanned} cached={preview.Cached} wouldCallLlm={data.wouldProcessWithLlm} (pass --preview-llm to call LLM without renaming)");
            return ExitCodes.Ok;
        }

        var runOpts = TitlePipelineOptions.FromConfig(cfg);
        runOpts.DryRun = dryRun;
        runOpts.ApplyOnly = applyOnly;
        runOpts.Force = force;
        runOpts.OnlyFilter = cli.GetString("only");
        runOpts.Limit = cli.GetInt("limit");
        if (!cli.Json)
            runOpts.OnProgress = ev => Console.WriteLine($"[{ev.Type}] {ev.File ?? ""} {ev.Message ?? ""}".Trim());

        var res = await TitlePipeline.RunAsync(runOpts).ConfigureAwait(false);
        int exitCode = res.AuthFailed ? ExitCodes.AuthExpired
            : res.Failed > 0 ? ExitCodes.PartialFailure
            : ExitCodes.Ok;
        string summary = $"scanned={res.Scanned} cached={res.Cached} todo={res.Todo} ok={res.Succeeded} failed={res.Failed} renamed={res.Renamed}";

        if (cli.Json)
        {
            var env = exitCode == ExitCodes.Ok
                ? JsonEnvelope<TitlePipelineResult>.Success("title " + sub, res, summary)
                : JsonEnvelope<TitlePipelineResult>.Failure("title " + sub, exitCode, summary, res.AuthFailed ? "auth_expired" : "partial_failure", res, summary);
            Program.EmitJson(env, cli.Compact);
        }
        else
        {
            Console.WriteLine($"title: {summary}");
            foreach (var e in res.Errors.Take(10)) Console.Error.WriteLine($"  err: {e}");
        }
        return exitCode;
    }

    public static async Task<int> RunManifestAsync(string cfgPath, CliArgs cli)
    {
        var cfg = NwzlConfig.Load(cfgPath);
        string sub = cli.GetSubcommand("build");
        if (sub != "build")
        {
            string msg = $"unknown manifest subcommand: {sub}";
            if (cli.Json) Program.EmitJson(JsonEnvelope<object>.Failure("manifest", ExitCodes.ConfigError, msg, "unknown_subcommand"), cli.Compact);
            else Console.Error.WriteLine($"ERROR: {msg}");
            return ExitCodes.ConfigError;
        }

        var opts = ManifestBuildOptions.FromConfig(cfg);
        if (cli.HasFlag("force")) opts.Incremental = false;
        else if (cli.HasFlag("incremental")) opts.Incremental = true;
        if (cli.HasFlag("no-sprites")) opts.SpriteFrames = 0;

        var res = await ManifestBuilder.BuildAsync(opts).ConfigureAwait(false);
        int exitCode = res.Failed > 0 ? ExitCodes.PartialFailure : ExitCodes.Ok;
        string summary = $"videos={res.TotalVideos} reused={res.Reused} processed={res.Processed} failed={res.Failed} pruned={res.PrunedImages} elapsed={res.ElapsedSeconds:0.0}s";

        if (cli.Json)
        {
            var env = exitCode == ExitCodes.Ok
                ? JsonEnvelope<ManifestBuildResult>.Success("manifest build", res, summary)
                : JsonEnvelope<ManifestBuildResult>.Failure("manifest build", exitCode, summary, "partial_failure", res, summary);
            Program.EmitJson(env, cli.Compact);
        }
        else
        {
            Console.WriteLine($"manifest: {summary}");
            Console.WriteLine($"  path: {res.ManifestPath}");
            foreach (var e in res.Errors.Take(10)) Console.Error.WriteLine($"  err: {e}");
        }
        return exitCode;
    }

    public static async Task<int> RunServeAsync(string cfgPath, CliArgs cli)
    {
        var cfg = NwzlConfig.Load(cfgPath);
        var opts = MediaServerOptions.FromConfig(cfg);
        if (cli.GetString("host") is string host) opts.Host = host;
        if (cli.GetInt("port") is int port) opts.Port = port;
        if (cli.HasFlag("allow-lan")) opts.AllowLan = true;
        if (cli.GetString("https-pfx") is string pfx) opts.HttpsPfxPath = Path.GetFullPath(pfx);
        if (cli.GetString("pin") is string pin) opts.Pin = pin;
        if (cli.GetString("pwa-disguise") is string disguise) opts.PwaDisguise = disguise;
        if (cli.GetString("pwa-name") is string pwaName) opts.PwaName = pwaName;
        if (cli.HasFlag("no-subtitles")) opts.EnableSubtitles = false;
        bool noQr = cli.HasFlag("no-qr");

        // If web/ wasn't found next to config, fall back to web/ alongside executable.
        if (!Directory.Exists(opts.WebRoot))
        {
            string besideExe = Path.Combine(AppContext.BaseDirectory, "web");
            if (Directory.Exists(besideExe)) opts.WebRoot = besideExe;
        }

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += handler;
        try
        {
            await using var server = new MediaServer(opts, msg =>
            {
                if (!cli.Json) Console.WriteLine(msg);
            });
            await server.StartAsync(cts.Token).ConfigureAwait(false);
            var lanUrls = BuildLanUrls(server.BoundUrls, opts.AllowLan);
            if (cli.Json)
            {
                Program.EmitJson(JsonEnvelope<object>.Success("serve", new
                {
                    eventName = "server_ready",
                    urls = server.BoundUrls,
                    lanUrls,
                    pinEnabled = server.PinEnabled,
                    pwaDisguise = opts.PwaDisguise,
                    subtitlesEnabled = opts.EnableSubtitles,
                }, $"listening on {string.Join(", ", server.BoundUrls)}"), compact: true);
            }
            else
            {
                Console.WriteLine($"nwzl serve listening: {string.Join(", ", server.BoundUrls)} (pin={(server.PinEnabled ? "on" : "off")}, disguise={opts.PwaDisguise}, subtitles={(opts.EnableSubtitles ? "on" : "off")})");
                if (lanUrls.Count > 0)
                {
                    Console.WriteLine($"LAN URL: {lanUrls[0]}");
                    if (!noQr && lanUrls[0].Length <= AsciiQr.MaxUtf8Bytes)
                    {
                        Console.WriteLine("Scan with phone on the same Wi-Fi:");
                        Console.WriteLine(AsciiQr.RenderTerminal(lanUrls[0], quietZone: 2));
                    }
                }
                else if (opts.AllowLan)
                {
                    Console.WriteLine("note: --allow-lan enabled, but host is loopback; pass --host 0.0.0.0 to bind LAN.");
                }
            }
            await server.WaitForShutdownAsync(cts.Token).ConfigureAwait(false);
            return ExitCodes.Ok;
        }
        catch (InvalidOperationException ex)
        {
            if (cli.Json) Program.EmitJson(JsonEnvelope<object>.Failure("serve", ExitCodes.ConfigError, ex.Message, "server_config_error"), cli.Compact);
            else Console.Error.WriteLine($"ERROR: {ex.Message}");
            return ExitCodes.ConfigError;
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }

    public static async Task<int> RunTranscodeAsync(string cfgPath, CliArgs cli)
    {
        var cfg = NwzlConfig.Load(cfgPath);
        var opts = TranscoderOptions.FromConfig(cfg);
        if (cli.GetString("out") is string outDir) opts.OutDir = Path.GetFullPath(outDir);
        if (cli.HasFlag("replace")) opts.Replace = true;
        if (cli.HasFlag("all") || cli.HasFlag("include-compatible")) opts.OnlyIncompatible = false;
        bool apply = cli.HasFlag("apply") || cli.HasFlag("execute");
        opts.DryRun = cli.HasFlag("dry-run") || !apply;
        if (cli.GetInt("crf") is int crf) opts.Crf = crf;
        if (cli.GetInt("max-height") is int maxH) opts.MaxHeight = maxH;
        if (cli.GetString("audio-bitrate") is string ab) opts.AudioBitrate = ab;
        if (cli.GetString("hwaccel") is string hw) opts.HwAccel = hw;
        if (cli.GetString("vaapi-device") is string vaapiDev) opts.VaapiDevice = vaapiDev;
        if (cli.GetInt("concurrency") is int conc) opts.Concurrency = conc;
        if (cli.GetString("only") is string only) opts.OnlyFilter = only;
        if (cli.GetInt("limit") is int limit) opts.Limit = limit;
        if (cli.GetString("report") is string report) opts.ReportFile = Path.GetFullPath(report);
        if (!cli.Json)
            opts.OnProgress = ev => Console.WriteLine($"[{ev.Type}] {ev.File ?? ""} {ev.Message ?? ""}".Trim());

        TranscodeResult res;
        try
        {
            res = await Transcoder.RunAsync(opts).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            if (cli.Json) Program.EmitJson(JsonEnvelope<object>.Failure("transcode", ExitCodes.ConfigError, ex.Message, "invalid_config"), cli.Compact);
            else Console.Error.WriteLine($"ERROR: {ex.Message}");
            return ExitCodes.ConfigError;
        }
        int exitCode = res.Failed > 0 ? ExitCodes.PartialFailure : ExitCodes.Ok;
        string summary = $"scanned={res.Scanned} matched={res.Matched} planned={res.Planned} transcoded={res.Transcoded} skipped={res.Skipped} failed={res.Failed} dryRun={res.DryRun}";

        if (cli.Json)
        {
            var env = exitCode == ExitCodes.Ok
                ? JsonEnvelope<TranscodeResult>.Success("transcode", res, summary)
                : JsonEnvelope<TranscodeResult>.Failure("transcode", exitCode, summary, "partial_failure", res, summary);
            Program.EmitJson(env, cli.Compact);
        }
        else
        {
            Console.WriteLine($"transcode: {summary}");
            if (opts.DryRun && res.Planned > 0)
                Console.WriteLine("  (dry-run only; pass --apply to encode with ffmpeg)");
            foreach (var e in res.Errors.Take(10)) Console.Error.WriteLine($"  err: {e}");
        }
        return exitCode;
    }

    public static async Task<int> RunDedupeAsync(string cfgPath, CliArgs cli)
    {
        var cfg = NwzlConfig.Load(cfgPath);
        if (cli.GetSubcommand("") == "restore")
        {
            var restoreOpts = DedupeRestoreOptions.FromConfig(cfg);
            if (cli.GetString("log") is string restoreLog) restoreOpts.LogFile = Path.GetFullPath(restoreLog);
            if (cli.GetString("batch") is string batch) restoreOpts.Batch = batch;
            if (cli.HasFlag("all")) restoreOpts.All = true;
            bool apply = cli.HasFlag("apply") || cli.HasFlag("execute");
            restoreOpts.Apply = apply && !cli.HasFlag("dry-run");
            restoreOpts.DryRun = !restoreOpts.Apply;

            var restoreRes = await DedupeTool.RestoreAsync(restoreOpts).ConfigureAwait(false);
            int restoreExit = restoreRes.FailedCount > 0 ? ExitCodes.PartialFailure : ExitCodes.Ok;
            string restoreSummary = $"batches={restoreRes.BatchesProcessed} candidates={restoreRes.TotalCandidates} restored={restoreRes.RestoredCount} skipped={restoreRes.SkippedCount} failed={restoreRes.FailedCount} dryRun={restoreRes.DryRun}";

            if (cli.Json)
            {
                var env = restoreExit == ExitCodes.Ok
                    ? JsonEnvelope<DedupeRestoreResult>.Success("dedupe restore", restoreRes, restoreSummary)
                    : JsonEnvelope<DedupeRestoreResult>.Failure("dedupe restore", restoreExit, restoreSummary, "partial_failure", restoreRes, restoreSummary);
                Program.EmitJson(env, cli.Compact);
            }
            else
            {
                Console.WriteLine($"dedupe restore: {restoreSummary}");
                if (restoreOpts.DryRun && restoreRes.Items.Any(i => i.Status == "would_restore"))
                    Console.WriteLine("  (dry-run only; pass --apply to restore files from trash)");
                foreach (var e in restoreRes.Errors.Take(10)) Console.Error.WriteLine($"  err: {e}");
            }
            return restoreExit;
        }

        var opts = DedupeOptions.FromConfig(cfg);
        if (cli.GetString("trash-dir") is string trash) opts.TrashDir = Path.GetFullPath(trash);
        if (cli.GetString("log") is string logPath) opts.LogFile = Path.GetFullPath(logPath);
        if (cli.HasFlag("probe-dimensions")) opts.ProbeDimensions = true;
        if (cli.HasFlag("fast")) opts.VerifyFullSha256 = false;
        bool moveToTrash = cli.HasFlag("move-to-trash") || cli.HasFlag("apply");
        opts.MoveToTrash = moveToTrash && !cli.HasFlag("dry-run");
        opts.DryRun = !opts.MoveToTrash;

        var res = await DedupeTool.RunAsync(opts).ConfigureAwait(false);
        string summary = $"scanned={res.Scanned} groups={res.GroupCount} duplicates={res.DuplicateFileCount} moved={res.MovedCount} reclaimableBytes={res.ReclaimableBytes} dryRun={res.DryRun}";

        if (cli.Json)
            Program.EmitJson(JsonEnvelope<DedupeResult>.Success("dedupe", res, summary), cli.Compact);
        else
        {
            Console.WriteLine($"dedupe: {summary}");
            if (opts.DryRun && res.DuplicateFileCount > 0)
                Console.WriteLine("  (dry-run only; pass --move-to-trash to safely move duplicates to trash dir)");
            if (!string.IsNullOrEmpty(res.LogPath))
                Console.WriteLine($"  undo log: {res.LogPath}");
        }
        return ExitCodes.Ok;
    }

    private static List<string> BuildLanUrls(IReadOnlyList<string> boundUrls, bool allowLan)
    {
        var result = new List<string>();
        if (!allowLan) return result;
        string? lanIp = DetectPrimaryLanIpv4();
        if (string.IsNullOrEmpty(lanIp)) return result;

        foreach (var raw in boundUrls)
        {
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) continue;
            if (uri.Host is "0.0.0.0" or "::" or "[::]" or "*" or "+")
            {
                var b = new UriBuilder(uri) { Host = lanIp };
                result.Add(b.Uri.ToString().TrimEnd('/'));
            }
            else if (!System.Net.IPAddress.TryParse(uri.Host, out var ip) || !System.Net.IPAddress.IsLoopback(ip))
            {
                result.Add(raw.TrimEnd('/'));
            }
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? DetectPrimaryLanIpv4()
    {
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                    or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    var bytes = ua.Address.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254) continue; // skip APIPA
                    return ua.Address.ToString();
                }
            }
        }
        catch { }
        return null;
    }

    public static async Task<int> RunPipelineAsync(string cfgPath, CliArgs cli)
    {
        var cfg = NwzlConfig.Load(cfgPath);
        bool dryRun = cli.HasFlag("dry-run");
        bool applyOnly = cli.HasFlag("apply-only");
        bool noSprites = cli.HasFlag("no-sprites");

        int dlExit = await RunCommand.RunAsync(cfgPath, cli).ConfigureAwait(false);
        if (dlExit != ExitCodes.Ok) return dlExit;
        return await RunPostStagesAsync(cfg, cli, dryRun, applyOnly, noSprites).ConfigureAwait(false);
    }

    public static async Task<int> RunPostStagesAsync(NwzlConfig cfg, CliArgs cli, bool dryRun, bool applyOnly, bool noSprites)
    {
        var archive = await ArchiveBuilder.BuildAsync(ArchiveBuildOptions.FromConfig(cfg)).ConfigureAwait(false);

        var titleOpts = TitlePipelineOptions.FromConfig(cfg);
        titleOpts.DryRun = dryRun;
        titleOpts.ApplyOnly = applyOnly;
        TitlePipelineResult? title = null;
        if (!dryRun || applyOnly)
            title = await TitlePipeline.RunAsync(titleOpts).ConfigureAwait(false);

        var manifestOpts = ManifestBuildOptions.FromConfig(cfg);
        if (noSprites) manifestOpts.SpriteFrames = 0;
        var manifest = await ManifestBuilder.BuildAsync(manifestOpts).ConfigureAwait(false);

        int exitCode = title?.AuthFailed == true ? ExitCodes.AuthExpired
            : (archive.Missing > 0 || (title?.Failed ?? 0) > 0 || manifest.Failed > 0) ? ExitCodes.PartialFailure
            : ExitCodes.Ok;

        if (cli.Json)
        {
            var data = new { archive = new { archive.Total, archive.Downloaded, archive.SkippedDuplicate, archive.Missing }, title, manifest };
            var env = exitCode == ExitCodes.Ok
                ? JsonEnvelope<object>.Success("pipeline", data, "pipeline completed")
                : JsonEnvelope<object>.Failure("pipeline", exitCode, "pipeline finished with warnings/errors", title?.AuthFailed == true ? "auth_expired" : "partial_failure", data);
            Program.EmitJson(env, cli.Compact);
        }
        else
        {
            Console.WriteLine($"pipeline: archive={archive.Downloaded}/{archive.Total} (dup={archive.SkippedDuplicate}, missing={archive.Missing}), manifest={manifest.TotalVideos} (failed={manifest.Failed})");
        }
        return exitCode;
    }
}
