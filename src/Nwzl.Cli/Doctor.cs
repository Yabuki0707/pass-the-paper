using System.Net;
using Microsoft.Win32;
using Nwzl.Core.Accounts;
using Nwzl.Core.Common;
using Nwzl.Core.Config;
using Nwzl.Core.Lanes;
using Nwzl.Core.PikPak;
using Nwzl.Core.Pipeline;

namespace Nwzl.Cli;

public static class Doctor
{
    public static async Task<int> RunAsync(string cfgPath, CliArgs cli)
    {
        var checks = new List<DoctorCheck>();
        void Add(string name, string status, string detail)
        {
            checks.Add(new DoctorCheck(name, status, detail));
            if (!cli.Json)
            {
                string tag = status switch { "ok" => "ok   ", "warn" => "WARN ", _ => "FAIL " };
                Console.WriteLine($"{tag} {name}: {detail}");
            }
        }

        if (!File.Exists(cfgPath))
        {
            Add("config", "fail", $"not found: {cfgPath}");
            return Emit(cli, checks, ExitCodes.ConfigError, "config_missing");
        }

        NwzlConfig cfg;
        try
        {
            cfg = NwzlConfig.Load(cfgPath);
            Add("config", "ok", $"{cfg.Lanes.Count} lane(s), out={cfg.OutDir}");
        }
        catch (Exception ex)
        {
            Add("config", "fail", ex.Message);
            return Emit(cli, checks, ExitCodes.ConfigError, "config_invalid");
        }

        bool offline = cli.HasFlag("offline");

        // Links file
        string linksPath = cfg.ResolveLinksFile();
        if (!File.Exists(linksPath))
            Add("links", "warn", $"missing: {linksPath}");
        else
        {
            try
            {
                var links = ShareLinks.Load(linksPath);
                Add("links", "ok", $"{links.Files.Count} file(s)");
            }
            catch (Exception ex)
            {
                Add("links", "fail", $"invalid links file: {ex.Message}");
            }
        }

        // ffmpeg / ffprobe
        string? ffmpeg = FfmpegLocator.FindTool("ffmpeg", cfg.FfmpegDir);
        string? ffprobe = FfmpegLocator.FindTool("ffprobe", cfg.FfmpegDir);
        Add("ffmpeg", ffmpeg is not null ? "ok" : "warn", ffmpeg ?? "not found (required for title/manifest)");
        Add("ffprobe", ffprobe is not null ? "ok" : "warn", ffprobe ?? "not found (required for title/archive/manifest)");

        // usque binary (only relevant if any enabled usque lane exists)
        var enabledLanes = cfg.Lanes.Where(l => l.Enabled).ToList();
        if (enabledLanes.Any(l => l.Kind.Equals("usque", StringComparison.OrdinalIgnoreCase)))
        {
            string usqueExe = UsqueRestarter.ResolveUsqueExe(cfg);
            Add("usque", File.Exists(usqueExe) ? "ok" : "warn", File.Exists(usqueExe) ? usqueExe : $"missing: {usqueExe}");
        }

        // System proxy (Windows hint only)
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
                bool proxyOn = k?.GetValue("ProxyEnable") is int v && v == 1;
                string proxyServer = k?.GetValue("ProxyServer") as string ?? "";
                Add("system_proxy", proxyOn ? "ok" : "warn", proxyOn ? $"ON ({proxyServer})" : "OFF");
            }
            catch { }
        }

        // API proxy + lanes connectivity
        bool networkFail = false;
        if (!offline)
        {
            if (!string.IsNullOrWhiteSpace(cfg.ApiProxy))
            {
                string? ip = await ProbeIpAsync(cfg.ApiProxy).ConfigureAwait(false);
                if (ip is not null)
                    Add("api_proxy", "ok", $"{cfg.ApiProxy} -> egress={ip}");
                else
                {
                    Add("api_proxy", "fail", $"{cfg.ApiProxy} unreachable");
                    networkFail = true;
                }
            }

            if (enabledLanes.Count == 0)
            {
                Add("lanes", "fail", "no enabled lanes");
            }
            else
            {
                var results = await Task.WhenAll(enabledLanes.Select(async l => (Lane: l, Ip: await ProbeIpAsync(l.Proxy).ConfigureAwait(false)))).ConfigureAwait(false);
                var reachable = results.Where(r => r.Ip is not null).ToList();
                foreach (var r in results)
                {
                    if (r.Ip is null) Add($"lane:{r.Lane.Name}", "fail", $"unreachable ({r.Lane.Kind})");
                    else Add($"lane:{r.Lane.Name}", "ok", $"egress={r.Ip} ({r.Lane.Kind})");
                }
                int uniqueIps = reachable.Select(r => r.Ip).Distinct().Count();
                int dupGroups = reachable.GroupBy(r => r.Ip).Count(g => g.Count() > 1);
                Add("lanes_summary", reachable.Count > 0 ? "ok" : "fail",
                    $"{reachable.Count}/{results.Length} reachable, {uniqueIps} unique egress IPs, {dupGroups} duplicate group(s)");
                if (reachable.Count == 0) networkFail = true;
            }
        }
        else
        {
            Add("network_probes", "ok", "skipped (--offline)");
        }

        // Account pool (masked UIDs only!)
        string accountsDir = RunCommand.ResolveAccountPoolDir(cfg);
        var pool = AccountPool.LoadFromDirectory(accountsDir);
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bool authFail = false;
        Add("accounts", pool.Accounts.Count > 0 ? "ok" : "warn",
            $"{pool.Accounts.Count} account(s) in pool");

        foreach (var a in pool.Accounts)
        {
            string masked = AccountTokenStore.MaskUserId(a.UserId);
            string state = a.AccessToken.Length == 0 ? "no_access_token"
                : a.ExpiresAtMs > nowMs + 60_000 ? $"valid_{(a.ExpiresAtMs - nowMs) / 60000}m"
                : "expired_needs_refresh";
            Add($"account:{masked}", state.StartsWith("valid_", StringComparison.Ordinal) ? "ok" : "warn",
                a.UserId == pool.ActiveUserId ? $"{state} (active)" : state);
        }

        if (!offline && pool.Accounts.Count > 0)
        {
            var a = pool.Accounts.FirstOrDefault(x => x.UserId == pool.ActiveUserId) ?? pool.Accounts[0];
            string masked = AccountTokenStore.MaskUserId(a.UserId);
            try
            {
                using var handler = RunCommand.CreateApiHandler(cfg.ApiProxy);
                using var http = new HttpClient(handler);
                var client = new PikPakClient(http, new PikPakClientOptions
                {
                    DeviceId = a.DeviceId.Length > 0 ? a.DeviceId : pool.DeviceId,
                    RefreshToken = a.RefreshToken,
                    AccessToken = a.AccessToken,
                    ExpiresAtMs = a.ExpiresAtMs,
                });
                client.OnTokenRefreshed = _ =>
                    AccountTokenStore.Save(accountsDir, client.UserId, client.AccessToken, client.RefreshToken, client.ExpiresAtMs);
                await client.EnsureLoginAsync().ConfigureAwait(false);
                var (limit, usage) = await client.GetQuotaAsync().ConfigureAwait(false);
                Add($"login:{masked}", "ok", $"quota {usage / 1048576.0:0.0}/{limit / 1048576.0:0.0} MiB");
            }
            catch (PikPakAuthExpiredException ex)
            {
                Add($"login:{masked}", "fail", $"auth_expired code={ex.ErrorCode}: {ex.Message}");
                authFail = true;
            }
            catch (Exception ex)
            {
                Add($"login:{masked}", "fail", ex.Message);
                networkFail = true;
            }
        }

        // Running lock & status
        string lockPath = cfg.ResolveLockFile();
        var lockInfo = SingleInstanceLock.Inspect(lockPath, "nwzl", "pkdl", "dotnet");
        if (lockInfo is not null)
            Add("process_lock", lockInfo.IsAlive ? "ok" : "warn",
                lockInfo.IsAlive ? $"running pid={lockInfo.Pid}" : $"stale lock pid={lockInfo.Pid}");
        else
            Add("process_lock", "ok", "not running");

        string statusPath = cfg.ResolveStatusFile();
        var snap = StatusFile.ReadSnapshot(statusPath);
        if (snap is not null)
            Add("status", "ok", $"state={snap.State} files={snap.FilesDone}/{snap.FilesTotal} failed={snap.FilesFailed}");

        // Disk space
        try
        {
            string outDir = Path.GetFullPath(cfg.ResolveOutDir());
            string root = Path.GetPathRoot(outDir) ?? outDir;
            var drive = new DriveInfo(root);
            double freeGiB = drive.AvailableFreeSpace / 1073741824.0;
            Add("disk", freeGiB >= 5.0 ? "ok" : "warn", $"{drive.Name} {freeGiB:0.0} GiB free");
        }
        catch { }

        // LLM key presence (never print the key!)
        bool hasLlmKey = !string.IsNullOrWhiteSpace(cfg.TitlePipeline.ApiKey);
        Add("title_llm_key", hasLlmKey ? "ok" : "warn",
            hasLlmKey ? "configured" : "not set (set NWZL_LLM_API_KEY for remote vision API)");

        int fails = checks.Count(c => c.Status == "fail");
        int exitCode = fails == 0 ? ExitCodes.Ok
            : authFail ? ExitCodes.AuthExpired
            : networkFail ? ExitCodes.NetworkError
            : ExitCodes.GenericError;
        string? errCode = fails == 0 ? null : authFail ? "auth_expired" : networkFail ? "network_error" : "doctor_failed";
        return Emit(cli, checks, exitCode, errCode);
    }

    private static int Emit(CliArgs cli, List<DoctorCheck> checks, int exitCode, string? errorCode)
    {
        int fails = checks.Count(c => c.Status == "fail");
        int warns = checks.Count(c => c.Status == "warn");
        string summary = fails == 0 ? $"all ok ({warns} warning(s))" : $"{fails} failure(s), {warns} warning(s)";
        if (cli.Json)
        {
            var data = new { checks, failures = fails, warnings = warns };
            var env = exitCode == ExitCodes.Ok
                ? JsonEnvelope<object>.Success("doctor", data, summary)
                : JsonEnvelope<object>.Failure("doctor", exitCode, summary, errorCode, data, summary);
            Program.EmitJson(env, cli.Compact);
        }
        else
        {
            Console.WriteLine($"doctor: {summary}");
        }
        return exitCode;
    }

    public static async Task<string?> ProbeIpAsync(string proxy)
    {
        try
        {
            using var handler = new SocketsHttpHandler
            {
                Proxy = string.IsNullOrEmpty(proxy) ? null : new WebProxy(proxy),
                UseProxy = !string.IsNullOrEmpty(proxy),
                ConnectTimeout = TimeSpan.FromSeconds(6),
            };
            using var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            string ip = (await c.GetStringAsync("https://api.ipify.org").ConfigureAwait(false)).Trim();
            return ip.Length is > 0 and <= 64 ? ip : null;
        }
        catch
        {
            return null;
        }
    }

    private sealed record DoctorCheck(string Name, string Status, string Detail);
}
