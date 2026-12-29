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
            var data = new { status.Scanned, status.Cached, pending = Math.Max(0, status.Scanned - status.Cached), status.SummariesPath, status.Errors };
            if (cli.Json)
                Program.EmitJson(JsonEnvelope<object>.Success("title status", data, $"scanned={status.Scanned} cached={status.Cached}"), cli.Compact);
            else
                Console.WriteLine($"title status: scanned={status.Scanned} cached={status.Cached} pending={data.pending}");
            return ExitCodes.Ok;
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
                wouldProcessWithLlm = Math.Max(0, preview.Scanned - preview.Cached),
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
            if (cli.Json)
            {
                Program.EmitJson(JsonEnvelope<object>.Success("serve", new { eventName = "server_ready", urls = server.BoundUrls }, $"listening on {string.Join(", ", server.BoundUrls)}"), compact: true);
            }
            else
            {
                Console.WriteLine($"nwzl serve listening: {string.Join(", ", server.BoundUrls)}");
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
