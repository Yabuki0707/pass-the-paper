using Nwzl.Core.Common;
using Nwzl.Core.Config;

namespace Nwzl.Cli;

public static class LanesCommand
{
    public static async Task<int> RunAsync(string cfgPath, CliArgs cli)
    {
        var cfg = NwzlConfig.Load(cfgPath);
        string sub = cli.GetSubcommand("list");

        if (sub == "list")
        {
            var items = cfg.Lanes.Select(l => new
            {
                l.Name,
                l.Kind,
                l.Proxy,
                l.EgressIp,
                l.Conns,
                l.Enabled,
            }).ToList();

            if (cli.Json)
                Program.EmitJson(JsonEnvelope<object>.Success("lanes list", new { lanes = items }, $"{items.Count} lane(s)"), cli.Compact);
            else
                foreach (var l in items)
                    Console.WriteLine($"{l.Name,-18} {l.Kind,-8} enabled={l.Enabled,-5} {l.Proxy,-28} egress={l.EgressIp ?? "?"} conns={l.Conns}");
            return ExitCodes.Ok;
        }

        if (sub == "probe")
        {
            var enabled = cfg.Lanes.Where(l => l.Enabled).ToList();
            var res = await Task.WhenAll(enabled.Select(async l =>
            {
                string? ip = await Doctor.ProbeIpAsync(l.Proxy).ConfigureAwait(false);
                return new { l.Name, l.Kind, l.Proxy, reachable = ip is not null, egressIp = ip };
            })).ConfigureAwait(false);

            var dupGroups = res.Where(r => r.reachable && r.egressIp is not null)
                .GroupBy(r => r.egressIp!)
                .Where(g => g.Count() > 1)
                .Select(g => new { egressIp = g.Key, lanes = g.Select(x => x.Name).ToArray() })
                .ToList();

            int reachableCount = res.Count(r => r.reachable);
            int exitCode = reachableCount > 0 ? ExitCodes.Ok : ExitCodes.NetworkError;

            if (cli.Json)
            {
                var data = new { lanes = res, reachable = reachableCount, total = res.Length, duplicates = dupGroups };
                var env = exitCode == ExitCodes.Ok
                    ? JsonEnvelope<object>.Success("lanes probe", data, $"{reachableCount}/{res.Length} reachable")
                    : JsonEnvelope<object>.Failure("lanes probe", exitCode, "no lanes reachable", "lanes_unreachable", data);
                Program.EmitJson(env, cli.Compact);
            }
            else
            {
                foreach (var r in res)
                    Console.WriteLine($"{r.Name,-18} {r.Kind,-8} egress={r.egressIp ?? "FAIL"}");
                foreach (var g in dupGroups)
                    Console.WriteLine($"DUPLICATE egress {g.egressIp}: {string.Join(", ", g.lanes)}");
            }
            return exitCode;
        }

        if (sub == "restart")
        {
            string? laneName = cli.GetString("lane");
            if (string.IsNullOrWhiteSpace(laneName))
            {
                const string msg = "lanes restart requires --lane <name>";
                if (cli.Json) Program.EmitJson(JsonEnvelope<object>.Failure("lanes restart", ExitCodes.ConfigError, msg, "missing_lane"), cli.Compact);
                else Console.Error.WriteLine($"ERROR: {msg}");
                return ExitCodes.ConfigError;
            }

            var target = cfg.Lanes.FirstOrDefault(l => l.Name.Equals(laneName, StringComparison.OrdinalIgnoreCase));
            if (target is null)
            {
                string msg = $"lane not found: {laneName}";
                if (cli.Json) Program.EmitJson(JsonEnvelope<object>.Failure("lanes restart", ExitCodes.ConfigError, msg, "lane_not_found"), cli.Compact);
                else Console.Error.WriteLine($"ERROR: {msg}");
                return ExitCodes.ConfigError;
            }

            if (!target.Enabled || !target.Kind.Equals("usque", StringComparison.OrdinalIgnoreCase))
            {
                string msg = $"refusing to restart lane '{target.Name}' (kind={target.Kind}, enabled={target.Enabled}); only enabled usque lanes are restartable";
                if (cli.Json) Program.EmitJson(JsonEnvelope<object>.Failure("lanes restart", ExitCodes.ConfigError, msg, "lane_not_restartable"), cli.Compact);
                else Console.Error.WriteLine($"ERROR: {msg}");
                return ExitCodes.ConfigError;
            }

            var logs = new List<string>();
            var restarter = UsqueRestarter.Load(cfg, logs.Add);
            bool ok = await restarter.RestartAsync(target).ConfigureAwait(false);
            var data = new { lane = target.Name, restarted = ok, logs };
            if (cli.Json)
            {
                var env = ok
                    ? JsonEnvelope<object>.Success("lanes restart", data, $"restarted {target.Name}")
                    : JsonEnvelope<object>.Failure("lanes restart", ExitCodes.NetworkError, $"failed to restart {target.Name}", "lane_restart_failed", data);
                Program.EmitJson(env, cli.Compact);
            }
            else
            {
                foreach (var line in logs) Console.Error.WriteLine(line);
                Console.WriteLine(ok ? $"restarted {target.Name}" : $"failed to restart {target.Name}");
            }
            return ok ? ExitCodes.Ok : ExitCodes.NetworkError;
        }

        string err = $"unknown lanes subcommand: {sub}";
        if (cli.Json) Program.EmitJson(JsonEnvelope<object>.Failure("lanes", ExitCodes.ConfigError, err, "unknown_subcommand"), cli.Compact);
        else Console.Error.WriteLine($"ERROR: {err}");
        return ExitCodes.ConfigError;
    }
}
