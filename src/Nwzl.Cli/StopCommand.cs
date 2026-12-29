using System.Diagnostics;
using Nwzl.Core.Common;
using Nwzl.Core.Config;
using Nwzl.Core.Pipeline;

namespace Nwzl.Cli;

public static class StopCommand
{
    public static async Task<int> RunAsync(string cfgPath, CliArgs cli)
    {
        var cfg = NwzlConfig.Load(cfgPath);
        string lockPath = cfg.ResolveLockFile();
        if (!File.Exists(lockPath))
        {
            string legacy = Path.Combine(cfg.BaseDir, "pkdl.lock");
            if (File.Exists(legacy)) lockPath = legacy;
        }

        string stopFlag = cfg.ResolveStopFlagFile();
        int timeoutSec = Math.Clamp(cli.GetInt("timeout") ?? 15, 1, 120);

        var info = SingleInstanceLock.Inspect(lockPath, "nwzl", "pkdl", "dotnet");
        if (info is null)
        {
            var data = new { stopped = false, reason = "not_running", lockPath };
            if (cli.Json)
                Program.EmitJson(JsonEnvelope<object>.Success("stop", data, "no active lock file"), cli.Compact);
            else
                Console.WriteLine("no active lock file; nothing to stop");
            return ExitCodes.Ok;
        }

        if (!info.IsAlive)
        {
            try { File.Delete(lockPath); } catch { }
            var data = new { stopped = false, staleLockRemoved = true, pid = info.Pid, lockPath };
            if (cli.Json)
                Program.EmitJson(JsonEnvelope<object>.Success("stop", data, $"removed stale lock (pid {info.Pid})"), cli.Compact);
            else
                Console.WriteLine($"pid {info.Pid} not running (or mismatched process); removed stale lock");
            return ExitCodes.Ok;
        }

        // 1. Signal graceful shutdown via stop.flag
        AtomicFile.WriteAllText(stopFlag, DateTimeOffset.UtcNow.ToString("O"));
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(timeoutSec);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (SingleInstanceLock.Inspect(lockPath, "nwzl", "pkdl", "dotnet")?.IsAlive != true)
            {
                try { if (File.Exists(stopFlag)) File.Delete(stopFlag); } catch { }
                var data = new { stopped = true, method = "graceful_flag", pid = info.Pid };
                if (cli.Json)
                    Program.EmitJson(JsonEnvelope<object>.Success("stop", data, $"gracefully stopped pid {info.Pid}"), cli.Compact);
                else
                    Console.WriteLine($"gracefully stopped pid {info.Pid}");
                return ExitCodes.Ok;
            }
            await Task.Delay(250).ConfigureAwait(false);
        }

        // 2. Escalate to force-kill ONLY after verifying process identity again!
        bool killed = false;
        if (info.Pid > 0 && ProcessProbe.IsProcessAlive(info.Pid, "nwzl", "pkdl", "dotnet"))
        {
            try
            {
                using var proc = Process.GetProcessById(info.Pid);
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(5000);
                killed = true;
            }
            catch (ArgumentException) { killed = true; }
        }

        try { if (File.Exists(stopFlag)) File.Delete(stopFlag); } catch { }
        try { if (File.Exists(lockPath)) File.Delete(lockPath); } catch { }

        var result = new { stopped = killed, method = killed ? "force_kill" : "process_vanished", pid = info.Pid };
        if (cli.Json)
            Program.EmitJson(JsonEnvelope<object>.Success("stop", result, $"stopped pid {info.Pid} ({result.method})"), cli.Compact);
        else
            Console.WriteLine($"stopped pid {info.Pid} ({result.method})");
        return ExitCodes.Ok;
    }
}
