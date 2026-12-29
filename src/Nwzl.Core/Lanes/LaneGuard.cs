using Nwzl.Core.Monitor;

namespace Nwzl.Core.Lanes;

/// <summary>
/// Egress lane guard: periodically probes enabled "usque" lanes through their local proxy,
/// updates EgressIp for IP deduplication, and restarts dead usque proxies with cooldown.
/// Never probes or restarts "direct" or disabled lanes, and never clobbers active CDN Cooling status.
/// </summary>
public sealed class LaneGuard
{
    private readonly Func<LaneRegistry> _registry;
    private readonly Func<LaneConfig, Task<string?>> _probe;
    private readonly Func<LaneConfig, Task<bool>> _restart;
    private readonly DownloadMonitor _monitor;
    private readonly TimeSpan _restartCooldown;
    private readonly Dictionary<string, DateTimeOffset> _lastRestart = new();
    private readonly Dictionary<string, int> _failStreak = new();
    private readonly object _lock = new();

    public LaneGuard(Func<LaneRegistry> registry,
        Func<LaneConfig, Task<string?>> probe,
        Func<LaneConfig, Task<bool>> restart,
        DownloadMonitor monitor,
        TimeSpan? restartCooldown = null)
    {
        _registry = registry;
        _probe = probe;
        _restart = restart;
        _monitor = monitor;
        _restartCooldown = restartCooldown ?? TimeSpan.FromMinutes(2);
    }

    private static bool IsManagedLane(LaneConfig cfg)
        => cfg.Enabled && string.Equals(cfg.Kind, "usque", StringComparison.OrdinalIgnoreCase);

    /// <summary>Probe all enabled usque lanes concurrently. Returns egress IP snapshot by lane name.</summary>
    public async Task<Dictionary<string, string?>> ProbeOnceAsync(CancellationToken ct)
    {
        var reg = _registry();
        var lanes = reg.All.Where(l => IsManagedLane(l.Config)).ToArray();
        var results = await Task.WhenAll(lanes.Select(async lane =>
        {
            string? ip = null;
            try { ip = await _probe(lane.Config).ConfigureAwait(false); }
            catch { ip = null; }
            return (lane: lane.Config, ip);
        })).ConfigureAwait(false);

        var outMap = new Dictionary<string, string?>();
        foreach (var (cfg, ip) in results)
        {
            ct.ThrowIfCancellationRequested();
            outMap[cfg.Name] = ip;
            var lane = reg.Find(cfg.Name);
            if (lane is null) continue;
            if (!string.IsNullOrEmpty(ip))
            {
                if (lane.Config.EgressIp != ip) reg.SetEgressIp(cfg.Name, ip);
                lock (_lock) _failStreak[cfg.Name] = 0;
                _monitor.SetLaneProbeOk(cfg.Name, true);

                // Do not overwrite CDN Cooling/Degraded/HalfOpen status just because ipify.org responded.
                var monStatus = _monitor.GetLaneStatus(cfg.Name);
                var healthStatus = lane.Health.Status;
                bool canMarkHealthy = monStatus is LaneStatus.Unknown or LaneStatus.Dead
                                      && healthStatus is LaneStatus.Unknown or LaneStatus.Healthy;
                if (canMarkHealthy)
                    _monitor.SetLaneState(cfg.Name, LaneStatus.Healthy, lane.Health.DispatchWeight);
            }
            else
            {
                _monitor.SetLaneProbeOk(cfg.Name, false);
                // Require 2 consecutive probe failures before restarting to avoid killing a busy lane.
                int streak;
                lock (_lock)
                {
                    streak = _failStreak.TryGetValue(cfg.Name, out var s) ? s + 1 : 1;
                    _failStreak[cfg.Name] = streak;
                }
                if (streak < 2) continue;
                bool canRestart;
                lock (_lock)
                {
                    canRestart = !_lastRestart.TryGetValue(cfg.Name, out var last)
                                 || DateTimeOffset.UtcNow - last >= _restartCooldown;
                    if (canRestart) _lastRestart[cfg.Name] = DateTimeOffset.UtcNow;
                }
                if (!canRestart) continue;
                _monitor.Event("WARN", $"lane {cfg.Name} probe failed x{streak}, restarting", cfg.Name);
                bool ok = false;
                try { ok = await _restart(cfg).ConfigureAwait(false); } catch { }
                if (ok)
                {
                    _monitor.Event("INFO", $"lane {cfg.Name} restarted", cfg.Name, eventType: "lane_restart_ok");
                }
                else
                {
                    _monitor.Event("ERROR", $"lane {cfg.Name} restart failed", cfg.Name, eventType: "lane_restart_failed");
                    var curMon = _monitor.GetLaneStatus(cfg.Name);
                    if (curMon is not LaneStatus.Cooling)
                        _monitor.SetLaneState(cfg.Name, LaneStatus.Dead, lane.Health.DispatchWeight);
                }
            }
        }
        return outMap;
    }

    /// <summary>Background loop calling ProbeOnceAsync every interval until cancelled.</summary>
    public async Task RunAsync(TimeSpan interval, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await ProbeOnceAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _monitor.Event("WARN", "lane guard: " + ex.Message); }
            try { await Task.Delay(interval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }
}
