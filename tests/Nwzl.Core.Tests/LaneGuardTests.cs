using Nwzl.Core.Lanes;
using Nwzl.Core.Monitor;

namespace Nwzl.Core.Tests;

public class LaneGuardTests
{
    private static LaneRegistry Reg(params string[] names)
    {
        var r = new LaneRegistry();
        foreach (var n in names)
            r.Add(new LaneConfig(n, "usque", $"http://127.0.0.1:{n}", null, 4));
        return r;
    }

    [Fact]
    public async Task Probe_sets_egress_ip_and_merges_duplicates()
    {
        var reg = Reg("18000", "18002");
        var guard = new LaneGuard(() => reg,
            p => Task.FromResult<string?>(p.Proxy.EndsWith("18000") ? "1.1.1.1" : "1.1.1.1"),
            _ => Task.FromResult(true), new DownloadMonitor());

        await guard.ProbeOnceAsync(CancellationToken.None);

        Assert.Equal("1.1.1.1", reg.Find("18000")!.Config.EgressIp);
        Assert.Single(reg.Groups);
    }

    [Fact]
    public async Task Failed_probe_restarts_once_within_cooldown()
    {
        var reg = Reg("18000");
        int restarts = 0;
        var guard = new LaneGuard(() => reg,
            _ => Task.FromResult<string?>(null),
            _ => { restarts++; return Task.FromResult(true); },
            new DownloadMonitor(), restartCooldown: TimeSpan.FromMinutes(1));

        // 连续失败 2 次才触发重启（避免把正在下载的出口误杀）
        await guard.ProbeOnceAsync(CancellationToken.None);
        await guard.ProbeOnceAsync(CancellationToken.None);
        await guard.ProbeOnceAsync(CancellationToken.None);
        await guard.ProbeOnceAsync(CancellationToken.None);

        Assert.Equal(1, restarts);
    }

    [Fact]
    public async Task Successful_probe_after_restart_resets_cooldown()
    {
        var reg = Reg("18000");
        int restarts = 0;
        string? nextIp = "2.2.2.2";
        var guard = new LaneGuard(() => reg,
            _ => Task.FromResult<string?>(nextIp),
            _ => { restarts++; return Task.FromResult(true); },
            new DownloadMonitor(), restartCooldown: TimeSpan.FromSeconds(0));

        await guard.ProbeOnceAsync(CancellationToken.None);
        nextIp = null;
        await guard.ProbeOnceAsync(CancellationToken.None);   // streak=1, no restart
        Assert.Equal(0, restarts);
        await guard.ProbeOnceAsync(CancellationToken.None);   // streak=2 -> restart
        Assert.Equal(1, restarts);
        nextIp = "3.3.3.3";
        await guard.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal("3.3.3.3", reg.Find("18000")!.Config.EgressIp);
        Assert.Equal(1, restarts);

        nextIp = null;
        await guard.ProbeOnceAsync(CancellationToken.None);   // streak=1
        await guard.ProbeOnceAsync(CancellationToken.None);   // streak=2 -> restart
        Assert.Equal(2, restarts);
    }

    [Fact]
    public async Task Guard_skips_direct_and_disabled_usque_lanes()
    {
        var reg = new LaneRegistry();
        reg.Add(new LaneConfig("direct", "direct", "", null, 4, Enabled: true));
        reg.Add(new LaneConfig("disabled-u", "usque", "http://127.0.0.1:18010", null, 4, Enabled: false));
        reg.Add(new LaneConfig("active-u", "usque", "http://127.0.0.1:18000", null, 4, Enabled: true));

        var probed = new List<string>();
        var restarted = new List<string>();
        var guard = new LaneGuard(() => reg,
            cfg => { probed.Add(cfg.Name); return Task.FromResult<string?>(null); },
            cfg => { restarted.Add(cfg.Name); return Task.FromResult(true); },
            new DownloadMonitor(), restartCooldown: TimeSpan.FromSeconds(0));

        await guard.ProbeOnceAsync(CancellationToken.None);
        await guard.ProbeOnceAsync(CancellationToken.None);

        Assert.All(probed, n => Assert.Equal("active-u", n));
        Assert.Single(restarted);
        Assert.Equal("active-u", restarted[0]);
    }

    [Fact]
    public async Task Successful_probe_does_not_clobber_cooling_lane_status()
    {
        var reg = Reg("18000");
        var lane = reg.Find("18000")!;
        lane.Health.ForceCooldown(TimeSpan.Zero);
        var monitor = new DownloadMonitor();
        monitor.RegisterLane("18000");
        monitor.SetLaneState("18000", LaneStatus.Cooling, lane.Health.DispatchWeight);

        var guard = new LaneGuard(() => reg,
            _ => Task.FromResult<string?>("203.0.113.10"),
            _ => Task.FromResult(true),
            monitor);

        await guard.ProbeOnceAsync(CancellationToken.None);

        var snap = monitor.Snapshot().Lanes.Single();
        Assert.Equal(LaneStatus.Cooling.ToString(), snap.Status);
        Assert.True(snap.ProbeOk);
        Assert.Equal("203.0.113.10", lane.Config.EgressIp);
    }

    [Fact]
    public async Task Successful_probe_transitions_dead_and_unknown_to_healthy()
    {
        var reg = Reg("18000", "18002");
        var monitor = new DownloadMonitor();
        monitor.RegisterLane("18000");
        monitor.RegisterLane("18002");
        monitor.SetLaneState("18000", LaneStatus.Dead, 1.0);

        var guard = new LaneGuard(() => reg,
            _ => Task.FromResult<string?>("203.0.113.20"),
            _ => Task.FromResult(true),
            monitor);

        await guard.ProbeOnceAsync(CancellationToken.None);

        Assert.Equal(LaneStatus.Healthy, monitor.GetLaneStatus("18000"));
        Assert.Equal(LaneStatus.Healthy, monitor.GetLaneStatus("18002"));
    }
}
