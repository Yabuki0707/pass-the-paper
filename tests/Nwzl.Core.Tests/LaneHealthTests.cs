using Nwzl.Core.Lanes;

namespace Nwzl.Core.Tests;

public class LaneHealthTests
{
    private static readonly TimeSpan T0 = TimeSpan.Zero;

    [Fact]
    public void New_lane_is_healthy_with_neutral_score()
    {
        var h = new LaneHealth("a");
        Assert.Equal(LaneStatus.Unknown, h.Status);
        Assert.True(h.IsUsable(T0));
    }

    [Fact]
    public void Success_marks_healthy_and_records_latency()
    {
        var h = new LaneHealth("a");
        h.RecordSuccess(T0, TimeSpan.FromMilliseconds(120));
        Assert.Equal(LaneStatus.Healthy, h.Status);
        Assert.Equal(TimeSpan.FromMilliseconds(120), h.Latency);
    }

    [Fact]
    public void Consecutive_failures_trip_breaker()
    {
        var h = new LaneHealth("a", failThreshold: 3, cooldown: TimeSpan.FromSeconds(60));
        h.RecordFailure(T0);
        h.RecordFailure(T0);
        Assert.True(h.IsUsable(T0)); // 未到阈值，仍可派活
        Assert.Equal(LaneStatus.Degraded, h.Status);
        h.RecordFailure(T0);
        Assert.Equal(LaneStatus.Cooling, h.Status);
        Assert.False(h.IsUsable(T0));
    }

    [Fact]
    public void Cooldown_expires_and_lane_becomes_probeable()
    {
        var h = new LaneHealth("a", failThreshold: 1, cooldown: TimeSpan.FromSeconds(30));
        h.RecordFailure(T0);
        Assert.False(h.IsUsable(T0));
        Assert.False(h.IsUsable(TimeSpan.FromSeconds(29)));
        Assert.True(h.IsUsable(TimeSpan.FromSeconds(31)));
        Assert.Equal(LaneStatus.HalfOpen, h.StatusAt(TimeSpan.FromSeconds(31)));
    }

    [Fact]
    public void Success_after_cooldown_restores_healthy()
    {
        var h = new LaneHealth("a", failThreshold: 1, cooldown: TimeSpan.FromSeconds(30));
        h.RecordFailure(T0);
        h.RecordSuccess(TimeSpan.FromSeconds(31), TimeSpan.FromMilliseconds(80));
        Assert.Equal(LaneStatus.Healthy, h.Status);
        Assert.Equal(0, h.ConsecutiveFailures);
    }

    [Fact]
    public void Slow_lane_gets_lower_dispatch_weight()
    {
        var fast = new LaneHealth("fast");
        var slow = new LaneHealth("slow");
        fast.RecordSuccess(T0, TimeSpan.FromMilliseconds(50), bytesPerSecond: 2_000_000);
        slow.RecordSuccess(T0, TimeSpan.FromMilliseconds(800), bytesPerSecond: 100_000);
        Assert.True(fast.DispatchWeight > slow.DispatchWeight);
    }

    [Fact]
    public void Weight_is_clamped_between_bounds()
    {
        var h = new LaneHealth("x");
        for (int i = 0; i < 50; i++) h.RecordFailure(T0);
        Assert.InRange(h.DispatchWeight, 0.0, 20.0);
        for (int i = 0; i < 50; i++) h.RecordSuccess(T0, TimeSpan.FromMilliseconds(1), 100_000_000);
        Assert.InRange(h.DispatchWeight, 0.0, 20.0);
    }
}
