namespace Nwzl.Core.Download;

/// <summary>滑动时间窗速度计。线程安全。</summary>
public sealed class SpeedMeter
{
    private readonly object _lock = new();
    private readonly TimeSpan _window;
    private readonly TimeSpan _minSpan;
    private readonly Queue<(TimeSpan At, long Bytes)> _samples = new();
    private long _total;
    private long _windowBytes;

    public SpeedMeter(TimeSpan? window = null, TimeSpan? minSpan = null)
    {
        _window = window ?? TimeSpan.FromSeconds(10);
        _minSpan = minSpan ?? TimeSpan.FromSeconds(1);
    }

    public long Total { get { lock (_lock) return _total; } }
    public double BytesPerSecond { get { lock (_lock) return RateLocked(_samples.Count > 0 ? _samples.Last().At : TimeSpan.Zero); } }

    public void Add(long bytes, TimeSpan at)
    {
        if (bytes <= 0) return;
        lock (_lock)
        {
            // 样本时间倒退：调用方换了时钟（pipeline 重试新建 Stopwatch 从 0 开始）。
            // 旧样本与新样本混在一个窗口里会把 span 算成负数，被最小分母兜底后放大成天量速率。
            if (_samples.Count > 0 && at < _samples.Last().At)
            {
                _samples.Clear();
                _windowBytes = 0;
            }
            _samples.Enqueue((at, bytes));
            _windowBytes += bytes;
            _total += bytes;
            Trim(at);
        }
    }

    public double RateAt(TimeSpan now)
    {
        lock (_lock)
        {
            Trim(now);
            if (_samples.Count < 2) return 0;
            double span = (_samples.Last().At - _samples.First().At).TotalSeconds;
            // 样本间隔极短时分母趋近 0，会把速率放大到不真实的天量值（例如 3KB 算出 1.3 GiB/s）。
            // 用最小时间跨度兜底：宁可低估，也不要给出荒谬的高值。
            double denom = Math.Max(span, _minSpan.TotalSeconds);
            return denom <= 0 ? 0 : _windowBytes / denom;
        }
    }

    private double RateLocked(TimeSpan now)
    {
        Trim(now);
        if (_samples.Count < 2) return 0;
        double span = (_samples.Last().At - _samples.First().At).TotalSeconds;
        double denom = Math.Max(span, _minSpan.TotalSeconds);
        return denom <= 0 ? 0 : _windowBytes / denom;
    }

    private void Trim(TimeSpan now)
    {
        while (_samples.Count > 0 && now - _samples.Peek().At > _window)
            _windowBytes -= _samples.Dequeue().Bytes;
    }

    public static string FormatBytes(long n)
    {
        if (n <= 0) return "0 B";
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double v = n;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{v:0} {units[i]}" : $"{v:0.0} {units[i]}";
    }
}
