using Nwzl.Core.Lanes;

namespace Nwzl.Core.Tests;

public class LaneRegistryTests
{
    private static LaneConfig Cfg(string name, string proxy, string? egressIp = null, string kind = "usque", int conns = 8)
        => new(name, kind, proxy, egressIp, conns);

    [Fact]
    public void Distinct_ips_are_distinct_groups()
    {
        var r = new LaneRegistry();
        r.Add(Cfg("a", "http://127.0.0.1:18000", "104.28.1.1"));
        r.Add(Cfg("b", "http://127.0.0.1:18002", "104.28.1.2"));
        Assert.Equal(2, r.Groups.Count);
    }

    [Fact]
    public void Same_egress_ip_is_deduplicated_into_one_group()
    {
        var r = new LaneRegistry();
        r.Add(Cfg("a", "http://127.0.0.1:18000", "104.28.1.1"));
        r.Add(Cfg("b", "http://127.0.0.1:18007", "104.28.1.1"));
        Assert.Single(r.Groups);
        Assert.Equal(2, r.Groups[0].Lanes.Count);
        Assert.Equal("a", r.Groups[0].Primary.Name);
    }

    [Fact]
    public void Unknown_ip_lanes_are_not_merged_together()
    {
        var r = new LaneRegistry();
        r.Add(Cfg("a", "http://127.0.0.1:18000", null));
        r.Add(Cfg("b", "http://127.0.0.1:18002", null));
        Assert.Equal(2, r.Groups.Count);
    }

    [Fact]
    public void SetEgressIp_merges_groups_and_recomputes()
    {
        var r = new LaneRegistry();
        r.Add(Cfg("a", "http://127.0.0.1:18000", null));
        r.Add(Cfg("b", "http://127.0.0.1:18002", null));
        Assert.Equal(2, r.Groups.Count);
        r.SetEgressIp("a", "1.1.1.1");
        r.SetEgressIp("b", "1.1.1.1");
        Assert.Single(r.Groups);
    }

    [Fact]
    public void Snapshot_reports_duplicate_ips_and_dead_lanes()
    {
        var r = new LaneRegistry();
        r.Add(Cfg("a", "http://127.0.0.1:18000", "1.1.1.1"));
        r.Add(Cfg("b", "http://127.0.0.1:18002", "1.1.1.1"));
        r.Add(Cfg("c", "http://127.0.0.1:18004", "2.2.2.2"));
        r.RecordFailure("c", TimeSpan.Zero);
        // 单次失败只是 Degraded，仍可派活，不算不可用
        Assert.Equal(0, r.Snapshot(TimeSpan.FromSeconds(1)).DeadOrCooling);
        r.RecordFailure("c", TimeSpan.Zero);
        r.RecordFailure("c", TimeSpan.Zero); // 达到阈值 -> Cooling
        var snap = r.Snapshot(TimeSpan.FromSeconds(1));
        Assert.Equal(1, snap.DuplicateGroups);
        Assert.Equal(1, snap.DeadOrCooling);
        Assert.Equal(2, snap.UniqueEgressIps);
    }
}
