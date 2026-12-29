using Nwzl.Core.Common;
using Nwzl.Core.Config;
using Nwzl.Core.Pipeline;

namespace Nwzl.Cli;

public static class StatusCommand
{
    public static int Run(string cfgPath, CliArgs cli)
    {
        var cfg = NwzlConfig.Load(cfgPath);
        string statusPath = cfg.ResolveStatusFile();
        int tail = Math.Clamp(cli.GetInt("tail") ?? 15, 0, 200);
        var snap = StatusFile.ReadSnapshot(statusPath);
        var lockInfo = SingleInstanceLock.Inspect(cfg.ResolveLockFile(), "nwzl", "pkdl", "dotnet");
        var events = tail > 0 ? StatusFile.ReadEvents(cfg.ResolveEventsFile(), tail) : Array.Empty<Nwzl.Core.Monitor.MonitorEvent>();

        if (snap is null)
        {
            if (cli.Json)
                Program.EmitJson(JsonEnvelope<object>.Failure("status", ExitCodes.ConfigError, $"no status snapshot at {statusPath}", "status_missing",
                    new { statusPath, running = lockInfo?.IsAlive == true, lockPid = lockInfo?.Pid }), cli.Compact);
            else
                Console.WriteLine($"no status yet ({statusPath}); running={lockInfo?.IsAlive == true}");
            return ExitCodes.ConfigError;
        }

        if (cli.Json)
        {
            var data = new
            {
                statusPath,
                running = lockInfo?.IsAlive == true,
                lockPid = lockInfo?.Pid,
                snapshot = snap,
                events,
            };
            Program.EmitJson(JsonEnvelope<object>.Success("status", data, $"state={snap.State} files={snap.FilesDone}/{snap.FilesTotal}"), cli.Compact);
            return ExitCodes.Ok;
        }

        Console.WriteLine(StatusReport.Render(snap));
        if (events.Length > 0)
        {
            Console.WriteLine("--- recent events ---");
            foreach (var e in events)
                Console.WriteLine($"{e.At:HH:mm:ss} {e.Level,-5} {e.Event ?? ""} {e.Lane ?? ""} {e.Message}");
        }
        return ExitCodes.Ok;
    }
}
