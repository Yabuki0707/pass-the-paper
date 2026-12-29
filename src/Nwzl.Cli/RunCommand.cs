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
