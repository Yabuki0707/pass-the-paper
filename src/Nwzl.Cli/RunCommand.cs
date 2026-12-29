using System.Net;
using System.Text.Json;
using Nwzl.Core.Accounts;
using Nwzl.Core.Common;
using Nwzl.Core.Config;
using Nwzl.Core.Download;
using Nwzl.Core.Lanes;
using Nwzl.Core.Monitor;
using Nwzl.Core.PikPak;
using Nwzl.Core.Pipeline;
using Nwzl.Core.Sources;

namespace Nwzl.Cli;

public static class RunCommand
{
    public static string ResolveAccountPoolDir(NwzlConfig cfg)
        => !string.IsNullOrWhiteSpace(cfg.AccountPoolDir)
            ? cfg.Resolve(cfg.AccountPoolDir)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pikpak_share_dl");

    public static SocketsHttpHandler CreateApiHandler(string apiProxy)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        if (!string.IsNullOrWhiteSpace(apiProxy))
        {
            handler.Proxy = new WebProxy(apiProxy);
            handler.UseProxy = true;
        }
        return handler;
    }

    public static async Task<int> RunAsync(string cfgPath, CliArgs cli)
    {
        var cfg = NwzlConfig.Load(cfgPath);
        bool dryRun = cli.HasFlag("dry-run");
        bool postPipeline = cli.HasFlag("post-pipeline");
        bool stopOnQuota = cli.HasFlag("stop-on-quota");
        string? fromFile = cli.GetString("from-file");
        string? preferredSource = cli.GetString("source");

        if (!string.IsNullOrWhiteSpace(fromFile))
            return await RunFromSourceFileAsync(cfg, cli, fromFile, preferredSource, dryRun, postPipeline).ConfigureAwait(false);

        if (dryRun)
        {
            var linksPath = cfg.ResolveLinksFile();
            var links = File.Exists(linksPath) ? ShareLinks.Load(linksPath) : new ShareLinks();
            string stateFull = cfg.ResolveStateFile();
            var state = new PipelineState(Path.GetDirectoryName(stateFull) ?? cfg.BaseDir, Path.GetFileName(stateFull));
            var dups = DuplicateMap.Load(cfg.ResolveDuplicatesFile());
            var enabledLanes = cfg.Lanes.Where(l => l.Enabled).Select(l => l.Name).ToList();
            int pending = links.Files.Count(f =>
            {
                if (dups.TryGetPrimary(f.Id, out _)) return false;
                var rec = state.Files.TryGetValue(f.Id, out var r) ? r : null;
                return rec is null || !string.Equals(rec.Status, "done", StringComparison.OrdinalIgnoreCase);
            });
            var preview = new
            {
                dryRun = true,
                totalLinks = links.Files.Count,
                pending,
                enabledLanes,
                outDir = cfg.ResolveOutDir(),
                postPipeline,
            };
            if (cli.Json)
                Program.EmitJson(JsonEnvelope<object>.Success("run", preview, $"dry-run: {pending}/{links.Files.Count} pending"), cli.Compact);
            else
                Console.WriteLine($"dry-run: {pending}/{links.Files.Count} pending, enabled lanes: {string.Join(", ", enabledLanes)}");
            return ExitCodes.Ok;
        }

        var monitor = new DownloadMonitor();
        monitor.AttachEventLog(new EventLog(cfg.ResolveEventsFile()));

        string accountsDir = ResolveAccountPoolDir(cfg);
        try { ChromeAccountSync.SyncInto(accountsDir); } catch { }

        var pool = AccountPool.LoadFromDirectory(accountsDir);
        var restarter = UsqueRestarter.Load(cfg, msg => monitor.Event("WARN", msg, lane: null, eventType: "lane_restart_failed"));
        var sharedRegistry = BuildRegistry(cfg);

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            var sup = new Supervisor(
                cfg,
                monitor,
                accountsDir,
                acct =>
                {
                    var handler = CreateApiHandler(cfg.ApiProxy);
                    var client = new PikPakClient(new HttpClient(handler), new PikPakClientOptions
                    {
                        DeviceId = acct.DeviceId.Length > 0 ? acct.DeviceId : pool.DeviceId,
                        RefreshToken = acct.RefreshToken,
                        AccessToken = acct.AccessToken,
                        ExpiresAtMs = acct.ExpiresAtMs,
                    });
                    client.OnTokenRefreshed = _ =>
                        AccountTokenStore.Save(accountsDir, client.UserId, client.AccessToken, client.RefreshToken, client.ExpiresAtMs);
                    return client;
                },
                () => sharedRegistry,
                new HttpBlockFetcher(),
                chromeSync: dir => ChromeAccountSync.SyncInto(dir),
                stopOnQuota: stopOnQuota);

            var guard = new LaneGuard(
                () => sharedRegistry,
                lane => Doctor.ProbeIpAsync(lane.Proxy),
                lane => restarter.RestartAsync(lane, cts.Token),
                monitor);

            try { await guard.ProbeOnceAsync(cts.Token).ConfigureAwait(false); } catch { }
            var guardTask = guard.RunAsync(TimeSpan.FromSeconds(30), cts.Token);

            int exitCode;
            try
            {
                exitCode = await sup.RunAsync(cts.Token).ConfigureAwait(false);
            }
            finally
            {
                cts.Cancel();
                try { await guardTask.ConfigureAwait(false); } catch { }
            }

            if (postPipeline && exitCode == ExitCodes.Ok)
            {
                exitCode = await MediaCommands.RunPostStagesAsync(cfg, cli, dryRun: false, applyOnly: false, noSprites: false).ConfigureAwait(false);
            }
            else if (cli.Json)
            {
                var data = new { outcome = sup.LastOutcome.ToString(), exitCode, statusPath = cfg.ResolveStatusFile() };
                var env = exitCode == ExitCodes.Ok
                    ? JsonEnvelope<object>.Success("run", data, $"outcome={sup.LastOutcome}")
                    : JsonEnvelope<object>.Failure("run", exitCode, $"outcome={sup.LastOutcome}", sup.LastOutcome.ToString(), data);
                Program.EmitJson(env, cli.Compact);
            }
            return exitCode;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static async Task<int> RunFromSourceFileAsync(NwzlConfig cfg, CliArgs cli, string fromFile, string? preferredSource, bool dryRun, bool postPipeline)
    {
        string full = Path.GetFullPath(fromFile);
        if (!File.Exists(full))
            throw new FileNotFoundException($"URL list file not found: {full}", full);

        var urls = (await File.ReadAllLinesAsync(full).ConfigureAwait(false))
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToList();

        string effectiveSource = string.IsNullOrWhiteSpace(preferredSource) ? cfg.DefaultSource : preferredSource;
        using var http = new HttpClient();
        var registry = SourceRegistry.CreateDefault(cfg, pikpakGateway: null, httpClient: http);
        var laneRegistry = BuildRegistry(cfg);
        string stateFull = cfg.ResolveStateFile();
        var state = new PipelineState(Path.GetDirectoryName(stateFull) ?? cfg.BaseDir, Path.GetFileName(stateFull));
        var renameMap = RenameMap.Load(cfg.Resolve(cfg.TitlePipeline.RenameLogFile));
        var duplicates = DuplicateMap.Load(cfg.ResolveDuplicatesFile());
        string outDir = cfg.ResolveOutDir();

        if (dryRun)
        {
            var routed = urls.Select(u =>
            {
                var src = registry.Resolve(u, effectiveSource);
                return new { source = src?.Name ?? "none", kind = src?.Kind ?? "none", url = MaskQuery(u) };
            }).ToList();
            var preview = new { dryRun = true, count = routed.Count, outDir, renameMapEntries = renameMap.Count, items = routed };
            if (cli.Json) Program.EmitJson(JsonEnvelope<object>.Success("run", preview, $"dry-run: {routed.Count} source URL(s)"), cli.Compact);
            else Console.WriteLine($"dry-run: {routed.Count} source URL(s) -> {outDir}");
            return ExitCodes.Ok;
        }

        var monitor = new DownloadMonitor();
        monitor.AttachEventLog(new EventLog(cfg.ResolveEventsFile()));
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            var pipeline = new FilePipeline(new HttpBlockFetcher(), state, outDir, laneRegistry, renameMap: renameMap, duplicates: duplicates, monitor: monitor);
            int ok = 0, failed = 0, skipped = 0;
            var errors = new List<string>();
            foreach (var u in urls)
            {
                if (cts.IsCancellationRequested) break;
                var src = registry.Resolve(u, effectiveSource);
                if (src is null)
                {
                    failed++;
                    errors.Add($"{MaskQuery(u)}: no source matched");
                    continue;
                }
                var item = SourceItem.FromUrl(u);
                var res = await pipeline.ProcessSourceItemAsync(src, item, cts.Token).ConfigureAwait(false);
                if (res.Outcome == FileOutcome.Done) ok++;
                else if (res.Outcome == FileOutcome.Skipped) skipped++;
                else
                {
                    failed++;
                    errors.Add($"{MaskQuery(u)}: {res.Outcome} {res.Error}".Trim());
                }
            }

            int exitCode = cts.IsCancellationRequested ? ExitCodes.Interrupted
                : failed == 0 ? ExitCodes.Ok
                : ok == 0 && skipped == 0 ? ExitCodes.NetworkError
                : ExitCodes.PartialFailure;

            if (postPipeline && exitCode == ExitCodes.Ok)
                return await MediaCommands.RunPostStagesAsync(cfg, cli, dryRun: false, applyOnly: false, noSprites: false).ConfigureAwait(false);

            var data = new { total = urls.Count, downloaded = ok, skipped, failed, errors, outDir };
            if (cli.Json)
            {
                var env = exitCode == ExitCodes.Ok
                    ? JsonEnvelope<object>.Success("run", data, $"downloaded={ok} skipped={skipped} failed={failed}")
                    : JsonEnvelope<object>.Failure("run", exitCode, $"downloaded={ok} skipped={skipped} failed={failed}", "source_run_failed", data);
                Program.EmitJson(env, cli.Compact);
            }
            else
            {
                Console.WriteLine($"run --from-file: downloaded={ok} skipped={skipped} failed={failed}");
                foreach (var err in errors.Take(10)) Console.Error.WriteLine($"  err: {err}");
            }
            return exitCode;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static string MaskQuery(string raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return raw;
        return string.IsNullOrEmpty(uri.Query)
            ? uri.GetLeftPart(UriPartial.Path)
            : uri.GetLeftPart(UriPartial.Path) + "?***";
    }

    private static LaneRegistry BuildRegistry(NwzlConfig cfg)
    {
        var reg = new LaneRegistry();
        foreach (var l in cfg.Lanes)
        {
            var cfgLane = l;
            if (cfgLane.Kind.Equals("worker", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(cfgLane.UrlPrefix))
            {
                var wf = Path.Combine(cfg.BaseDir, "worker_egress.json");
                if (File.Exists(wf))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(wf));
                        string prefix = doc.RootElement.TryGetProperty("prefix", out var p) ? p.GetString() ?? "" : "";
                        if (prefix.Length > 0) cfgLane = cfgLane with { UrlPrefix = prefix };
                    }
                    catch { }
                }
            }
            reg.Add(cfgLane);
        }
        return reg;
    }
}
