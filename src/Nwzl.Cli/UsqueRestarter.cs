using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nwzl.Core.Accounts;
using Nwzl.Core.Common;
using Nwzl.Core.Config;
using Nwzl.Core.Lanes;
using Nwzl.Core.PikPak;
using Nwzl.Core.Pipeline;

namespace Nwzl.Cli;

public sealed class UsqueRestarter
{
    private readonly string _usqueDir;
    private readonly string _exe;
    private readonly Dictionary<int, string> _portConfigs = new();
    private readonly Action<string>? _log;

    private UsqueRestarter(string usqueDir, string exe, Action<string>? log)
    {
        _usqueDir = usqueDir;
        _exe = exe;
        _log = log;
    }

    public static string ResolveUsqueExe(NwzlConfig cfg)
    {
        string usqueDir = cfg.UsqueDir.Length > 0
            ? cfg.Resolve(cfg.UsqueDir)
            : Path.GetFullPath(Path.Combine(cfg.BaseDir, "..", "tools", "usque"));
        return Path.Combine(usqueDir, OperatingSystem.IsWindows() ? "usque.exe" : "usque");
    }

    public static UsqueRestarter Load(NwzlConfig cfg, Action<string>? log = null)
    {
        string usqueDir = cfg.UsqueDir.Length > 0
            ? cfg.Resolve(cfg.UsqueDir)
            : Path.GetFullPath(Path.Combine(cfg.BaseDir, "..", "tools", "usque"));
        string exe = Path.Combine(usqueDir, OperatingSystem.IsWindows() ? "usque.exe" : "usque");
        var r = new UsqueRestarter(usqueDir, exe, log);
        try
        {
            string mapPath = Path.Combine(usqueDir, "ports.json");
            if (File.Exists(mapPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(mapPath));
                if (doc.RootElement.TryGetProperty("ports", out var ports))
                    foreach (var p in ports.EnumerateObject())
                        if (int.TryParse(p.Name, out int port))
                            r._portConfigs[port] = p.Value.GetString() ?? "";
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"usque ports.json read error: {ex.Message}");
        }
        return r;
    }

    public async Task<bool> RestartAsync(LaneConfig lane, CancellationToken ct = default)
    {
        if (!lane.Enabled) return false;
        if (!lane.Kind.Equals("usque", StringComparison.OrdinalIgnoreCase)) return false;
        if (!TryGetPort(lane.Proxy, out int port)) return false;
        if (!_portConfigs.TryGetValue(port, out var cfgFile) || cfgFile.Length == 0)
        {
            _log?.Invoke($"lane {lane.Name}: no ports.json entry for port {port}");
            return false;
        }
        if (!File.Exists(_exe))
        {
            _log?.Invoke($"lane {lane.Name}: usque binary missing at {_exe}");
            return false;
        }

        await KillUsqueListenerAsync(port, ct).ConfigureAwait(false);

        Process? proc = null;
        var stderrLines = new List<string>();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _exe,
                WorkingDirectory = _usqueDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("http-proxy");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(cfgFile);
            psi.ArgumentList.Add("-b");
            psi.ArgumentList.Add("127.0.0.1");
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add(port.ToString());

            proc = new Process { StartInfo = psi };
            proc.OutputDataReceived += (_, _) => { };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    lock (stderrLines)
                    {
                        if (stderrLines.Count < 20) stderrLines.Add(e.Data);
                    }
                }
            };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            // Verify TCP port accepts connections and process stays alive instead of a blind sleep.
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(8);
            while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                if (proc.HasExited)
                {
                    string err = CaptureStderr(stderrLines);
                    _log?.Invoke($"lane {lane.Name}: usque exited early (rc={proc.ExitCode}) {err}".Trim());
                    return false;
                }
                if (await IsTcpListeningAsync("127.0.0.1", port, ct).ConfigureAwait(false))
                    return true;
                await Task.Delay(250, ct).ConfigureAwait(false);
            }

            _log?.Invoke($"lane {lane.Name}: port {port} did not become ready within timeout {CaptureStderr(stderrLines)}".Trim());
            return false;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"lane {lane.Name}: usque start failed: {ex.Message}");
            return false;
        }
    }

    public static bool IsListenerUsque(int pid)
    {
        if (OperatingSystem.IsLinux())
            return TryGetLinuxExecutableName(pid) is { } exe && exe.Equals("usque", StringComparison.OrdinalIgnoreCase);
        return ProcessProbe.IsProcessAlive(pid, "usque");
    }

    public static IReadOnlyList<int> ParseSsListeningPids(string ssOutput, int port)
    {
        var pids = new List<int>();
        var seen = new HashSet<int>();
        string suffix = ":" + port;

        foreach (string rawLine in ssOutput.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) continue;
            if (!parts[0].Equals("LISTEN", StringComparison.OrdinalIgnoreCase)) continue;
            if (!parts[3].EndsWith(suffix, StringComparison.Ordinal)) continue;

            foreach (Match m in Regex.Matches(line, @"\bpid=(\d+)\b"))
            {
                if (int.TryParse(m.Groups[1].Value, out int pid) && pid > 0 && seen.Add(pid))
                    pids.Add(pid);
            }
        }
        return pids;
    }

    public static IReadOnlyList<int> ParseLsofPids(string lsofOutput)
    {
        var pids = new List<int>();
        var seen = new HashSet<int>();
        foreach (string rawLine in lsofOutput.Split('\n'))
        {
            if (int.TryParse(rawLine.Trim(), out int pid) && pid > 0 && seen.Add(pid))
                pids.Add(pid);
        }
        return pids;
    }

    public static IReadOnlyList<string> ParseProcNetTcpListeningInodes(string procNetTcpOutput, int port)
    {
        var inodes = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string rawLine in procNetTcpOutput.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 10) continue;
            if (!parts[3].Equals("0A", StringComparison.OrdinalIgnoreCase)) continue;

            int colon = parts[1].LastIndexOf(':');
            if (colon < 0) continue;
            if (!int.TryParse(parts[1][(colon + 1)..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int localPort))
                continue;
            if (localPort != port) continue;

            string inode = parts[9];
            if (inode.Length > 0 && inode != "0" && seen.Add(inode))
                inodes.Add(inode);
        }
        return inodes;
    }

    private static string CaptureStderr(List<string> lines)
    {
        lock (lines) return lines.Count == 0 ? "" : $"stderr=[{string.Join(" | ", lines)}]";
    }

    private static async Task<bool> IsTcpListeningAsync(string host, int port, CancellationToken ct)
    {
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(500);
            await tcp.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            return tcp.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetPort(string proxy, out int port)
    {
        port = 0;
        if (string.IsNullOrEmpty(proxy)) return false;
        if (Uri.TryCreate(proxy, UriKind.Absolute, out var uri) && uri.Port > 0)
        {
            port = uri.Port;
            return true;
        }
        string s = proxy.Replace("http://", "").Replace("https://", "");
        int i = s.LastIndexOf(':');
        return i >= 0 && int.TryParse(s[(i + 1)..].TrimEnd('/'), out port);
    }

    private async Task KillUsqueListenerAsync(int port, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            await KillWindowsUsqueListenerAsync(port, ct).ConfigureAwait(false);
        }
        else if (OperatingSystem.IsLinux())
        {
            await KillLinuxUsqueListenerAsync(port, ct).ConfigureAwait(false);
        }
    }

    private async Task KillWindowsUsqueListenerAsync(int port, CancellationToken ct)
    {
        try
        {
            var res = await ProcessProbe.RunCaptureAsync("netstat", new[] { "-ano" }, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            if (res.ExitCode != 0) return;

            var seen = new HashSet<int>();
            foreach (string line in res.StdOut.Split('\n'))
            {
                if (!line.Contains("LISTENING", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5) continue;
                if (!parts[1].EndsWith(":" + port, StringComparison.Ordinal)) continue;
                if (!int.TryParse(parts[^1], out int pid) || pid <= 0 || pid == Environment.ProcessId) continue;
                if (!seen.Add(pid)) continue;

                // Safety: ONLY terminate listeners whose executable name is usque!
                if (!IsListenerUsque(pid))
                {
                    string name = ProcessProbe.TryGetProcessName(pid) ?? "unknown";
                    _log?.Invoke($"refusing to kill non-usque listener on port {port}: pid={pid} name={name}");
                    continue;
                }

                try
                {
                    using var p = Process.GetProcessById(pid);
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(3000);
                }
                catch { }
            }
        }
        catch { }
    }

    private async Task KillLinuxUsqueListenerAsync(int port, CancellationToken ct)
    {
        var pids = await FindLinuxListeningPidsAsync(port, ct).ConfigureAwait(false);
        var seen = new HashSet<int>();

        foreach (int pid in pids)
        {
            if (pid <= 0 || pid == Environment.ProcessId || !seen.Add(pid)) continue;

            // Safety: ONLY terminate listeners whose /proc/<pid>/exe basename is strictly "usque"!
            string? exeName = TryGetLinuxExecutableName(pid);
            if (exeName is null || !exeName.Equals("usque", StringComparison.OrdinalIgnoreCase))
            {
                string reported = exeName ?? ProcessProbe.TryGetProcessName(pid) ?? "unknown";
                _log?.Invoke($"refusing to kill non-usque listener on port {port}: pid={pid} name={reported}");
                continue;
            }

            try
            {
                await ProcessProbe.RunCaptureAsync("kill", new[] { "-TERM", pid.ToString(CultureInfo.InvariantCulture) }, TimeSpan.FromSeconds(2), ct)
                    .ConfigureAwait(false);
            }
            catch { }

            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
            bool exited = false;
            while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                if (!ProcessProbe.IsProcessAlive(pid))
                {
                    exited = true;
                    break;
                }
                await Task.Delay(100, ct).ConfigureAwait(false);
            }

            if (!exited)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(2000);
                }
                catch { }
            }
        }
    }

    private static async Task<IReadOnlyList<int>> FindLinuxListeningPidsAsync(int port, CancellationToken ct)
    {
        try
        {
            var ssRes = await ProcessProbe.RunCaptureAsync("ss", new[] { "-ltnp" }, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            if (ssRes.ExitCode == 0)
            {
                var ssPids = ParseSsListeningPids(ssRes.StdOut, port);
                if (ssPids.Count > 0) return ssPids;
            }
        }
        catch { }

        try
        {
            var lsofRes = await ProcessProbe.RunCaptureAsync(
                "lsof",
                new[] { "-nP", $"-iTCP:{port}", "-sTCP:LISTEN", "-t" },
                TimeSpan.FromSeconds(5),
                ct).ConfigureAwait(false);
            if (lsofRes.ExitCode == 0)
            {
                var lsofPids = ParseLsofPids(lsofRes.StdOut);
                if (lsofPids.Count > 0) return lsofPids;
            }
        }
        catch { }

        return FindPidsFromProcNet(port);
    }

    private static IReadOnlyList<int> FindPidsFromProcNet(int port)
    {
        var inodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
        {
            try
            {
                if (!File.Exists(path)) continue;
                foreach (string inode in ParseProcNetTcpListeningInodes(File.ReadAllText(path), port))
                    inodes.Add(inode);
            }
            catch { }
        }
        if (inodes.Count == 0) return Array.Empty<int>();

        var pids = new List<int>();
        var seen = new HashSet<int>();
        try
        {
            foreach (string procDir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(procDir), out int pid) || pid <= 0) continue;
                string fdDir = Path.Combine(procDir, "fd");
                try
                {
                    if (!Directory.Exists(fdDir)) continue;
                    foreach (string fdPath in Directory.EnumerateFileSystemEntries(fdDir))
                    {
                        try
                        {
                            // Use raw symlink target (LinkTarget) because /proc/<pid>/fd/* socket links
                            // are non-path tokens like "socket:[12345]".
                            var fi = new FileInfo(fdPath);
                            string? target = fi.LinkTarget;
                            if (target is null) continue;
                            if (!target.StartsWith("socket:[", StringComparison.Ordinal) || !target.EndsWith(']')) continue;
                            string inode = target["socket:[".Length..^1];
                            if (inodes.Contains(inode) && seen.Add(pid))
                            {
                                pids.Add(pid);
                                break;
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
        catch { }
        return pids;
    }

    private static string? TryGetLinuxExecutableName(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            string exeLink = $"/proc/{pid}/exe";
            var fi = new FileInfo(exeLink);
            string? target = fi.LinkTarget ?? File.ResolveLinkTarget(exeLink, returnFinalTarget: false)?.FullName;
            if (string.IsNullOrWhiteSpace(target)) return null;

            const string deletedSuffix = " (deleted)";
            if (target.EndsWith(deletedSuffix, StringComparison.Ordinal))
                target = target[..^deletedSuffix.Length];
            return Path.GetFileName(target);
        }
        catch
        {
            return null;
        }
    }
}
