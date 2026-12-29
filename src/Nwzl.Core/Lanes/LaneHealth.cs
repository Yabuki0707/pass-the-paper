namespace Nwzl.Core.Lanes;

public enum LaneStatus
{
    Unknown = 0,
    Healthy = 1,
    Degraded = 2,
    Cooling = 3,
    HalfOpen = 4,
    Dead = 5,
}

/// <summary>
/// 单条出口的健康状态机：连续失败到阈值进入冷却，冷却期满转半开，成功恢复。
/// 派活权重由成功时的吞吐决定（慢出口少派活），夹在 [MinWeight, MaxWeight]。
/// </summary>
public sealed class LaneHealth
{
    public const double MinWeight = 0.05;
    public const double MaxWeight = 4.0;

    private readonly object _lock = new();
    private readonly int _failThreshold;
    private readonly TimeSpan _cooldown;
    private readonly Dictionary<string, int> _failStreakByKey = new();

    private int _consecutiveFailures;
    private TimeSpan _coolingUntil;
    private TimeSpan _lastNow;
    private bool _hasSuccess;
    private double _weight = 1.0;

    public string Name { get; }
    public TimeSpan Latency { get; private set; } = TimeSpan.Zero;
    public long BytesObserved { get; private set; }

    public LaneHealth(string name, int failThreshold = 3, TimeSpan? cooldown = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("name required", nameof(name));
        Name = name;
        _failThreshold = Math.Max(1, failThreshold);
        _cooldown = cooldown ?? TimeSpan.FromSeconds(30);
    }

    public int ConsecutiveFailures { get { lock (_lock) return _consecutiveFailures; } }

    /// <summary>在最近一次记录事件时刻的状态。</summary>
    public LaneStatus Status
    {
        get { lock (_lock) return StatusLocked(_lastNow); }
    }

    public LaneStatus StatusAt(TimeSpan now)
    {
        lock (_lock) return StatusLocked(now);
    }

    private LaneStatus StatusLocked(TimeSpan now)
    {
        if (_consecutiveFailures >= _failThreshold)
            return now < _coolingUntil ? LaneStatus.Cooling : LaneStatus.HalfOpen;
        if (_coolingUntil > TimeSpan.Zero && now >= _coolingUntil)
            return LaneStatus.HalfOpen;
        if (_consecutiveFailures > 0) return LaneStatus.Degraded;
        return _hasSuccess ? LaneStatus.Healthy : LaneStatus.Unknown;
    }

    public bool IsUsable(TimeSpan now)
    {
        lock (_lock)
        {
            return _consecutiveFailures < _failThreshold || now >= _coolingUntil;
        }
    }

    public double DispatchWeight
    {
        get { lock (_lock) return _weight; }
    }

    public void RecordSuccess(TimeSpan now, TimeSpan latency, double bytesPerSecond = 0)
    {
        lock (_lock)
        {
            _lastNow = now;
            _consecutiveFailures = 0;
            _coolingUntil = TimeSpan.Zero;
            _hasSuccess = true;
            Latency = latency;
            if (bytesPerSecond > 0)
            {
                BytesObserved += (long)bytesPerSecond;
                double target = Math.Clamp(bytesPerSecond / 500_000.0, MinWeight, MaxWeight);
                _weight = Math.Clamp(_weight * 0.7 + target * 0.3, MinWeight, MaxWeight);
            }
        }
    }

    public void RecordFailure(TimeSpan now)
    {
        lock (_lock)
        {
            _lastNow = now;
            _consecutiveFailures++;
            if (_consecutiveFailures >= _failThreshold)
                _coolingUntil = now + _cooldown;
            _weight = Math.Clamp(_weight * 0.5, MinWeight, MaxWeight);
        }
    }

    /// <summary>立刻进入冷却（例如收到 403/429 限流），不等连续失败达到阈值。</summary>
    public void ForceCooldown(TimeSpan now)
    {
        lock (_lock)
        {
            _lastNow = now;
            _consecutiveFailures = Math.Max(_consecutiveFailures, _failThreshold);
            _coolingUntil = now + _cooldown;
            _weight = Math.Clamp(_weight * 0.5, MinWeight, MaxWeight);
        }
    }

    /// <summary>按错误种类分别计数（区分限流与网络错误）；返回该类错误是否到阈值。</summary>
    public bool NoteErrorKind(string kind, int threshold = 3)
    {
        lock (_lock)
        {
            int n = _failStreakByKey.TryGetValue(kind, out var v) ? v + 1 : 1;
            _failStreakByKey[kind] = n;
            return n >= threshold;
        }
    }

    public void ResetErrorKind(string kind)
    {
        lock (_lock) _failStreakByKey.Remove(kind);
    }
}
