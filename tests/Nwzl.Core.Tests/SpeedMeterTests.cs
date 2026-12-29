using Nwzl.Core.Download;

namespace Nwzl.Core.Tests;

public class SpeedMeterTests
{
    [Fact]
    public void Reports_zero_initially()
    {
        var m = new SpeedMeter();
        Assert.Equal(0, m.BytesPerSecond);
    }

    [Fact]
    public void Computes_rate_over_window()
    {
        var m = new SpeedMeter(TimeSpan.FromSeconds(10));
        m.Add(1_000_000, TimeSpan.FromSeconds(0));
        m.Add(1_000_000, TimeSpan.FromSeconds(5));
        // 2,000,000 bytes over 5s => 400,000 B/s
        Assert.Equal(400_000, m.BytesPerSecond, 2);
    }

    [Fact]
    public void Window_drops_old_samples()
    {
        var m = new SpeedMeter(TimeSpan.FromSeconds(5));
        m.Add(1_000_000, TimeSpan.FromSeconds(0));
        // 10s later window has expired the sample
        Assert.Equal(0, m.RateAt(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void Total_accumulates_all_time()
    {
        var m = new SpeedMeter(TimeSpan.FromSeconds(5));
        m.Add(100, TimeSpan.Zero);
        m.Add(200, TimeSpan.FromSeconds(1));
        Assert.Equal(300, m.Total);
    }

    [Fact]
    public void Brief_burst_does_not_produce_inflated_rate()
    {
        var m = new SpeedMeter(TimeSpan.FromSeconds(10));
        // 只来了 2 个几乎同时的样本：不能因为分母接近 0 算出天量速度
        m.Add(1000, TimeSpan.FromSeconds(10));
        m.Add(2355, TimeSpan.FromSeconds(10.002));
        var rate = m.RateAt(TimeSpan.FromSeconds(10.002));
        Assert.True(rate < 10_000, $"rate was {rate}");
    }

    [Fact]
    public void Compute_rate_after_minimum_span_still_correct()
    {
        var m = new SpeedMeter(TimeSpan.FromSeconds(10));
        m.Add(1_000_000, TimeSpan.Zero);
        m.Add(1_000_000, TimeSpan.FromSeconds(1));
        Assert.Equal(2_000_000, m.RateAt(TimeSpan.FromSeconds(1)), 0);
    }

    [Fact]
    public void Format_is_human_readable()
    {
        Assert.Equal("0 B", SpeedMeter.FormatBytes(0));
        Assert.Equal("1.0 KiB", SpeedMeter.FormatBytes(1024));
        Assert.Equal("1.5 MiB", SpeedMeter.FormatBytes(1024 * 1024 * 3 / 2));
        Assert.Equal("2.0 GiB", SpeedMeter.FormatBytes(2L * 1024 * 1024 * 1024));
    }

    [Fact]
    public void Clock_rewind_discards_old_samples_instead_of_inflating()
    {
        // 旧时钟走到 100s 之后，新时钟从 0 开始（pipeline 重试新建 Stopwatch）
        var m = new SpeedMeter(TimeSpan.FromSeconds(10));
        for (int i = 0; i < 100; i++) m.Add(1_000_000, TimeSpan.FromSeconds(i));
        var before = m.RateAt(TimeSpan.FromSeconds(100));
        Assert.True(before <= 2_000_000, $"before rewind: {before}");

        m.Add(1_000_000, TimeSpan.FromSeconds(0));
        m.Add(1_000_000, TimeSpan.FromSeconds(1));
        var after = m.RateAt(TimeSpan.FromSeconds(1));
        Assert.Equal(2_000_000, after, 0);
        Assert.Equal(102_000_000, m.Total);
    }
}
