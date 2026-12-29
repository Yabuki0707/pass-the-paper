using System.Diagnostics;

namespace Nwzl.Core.Common;

/// <summary>单调时钟：测试可注入 ManualClock。</summary>
public interface IClock
{
    TimeSpan Now { get; }
}

public sealed class SystemClock : IClock
{
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    public TimeSpan Now => _sw.Elapsed;
}
