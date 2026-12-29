namespace Nwzl.Core.Lanes;

/// <summary>Static configuration for a download lane. UrlPrefix wraps target URLs when non-empty.</summary>
public sealed record LaneConfig(
    string Name,
    string Kind,          // usque | worker | vps | direct
    string Proxy,         // http://127.0.0.1:18000 etc.; empty for direct
    string? EgressIp,
    int Conns = 8,
    string? UrlPrefix = null,
    bool Enabled = true);

/// <summary>同一个出口 IP 下的全部 lane（只有 Primary 参与派活，其余作为备用）。</summary>
public sealed record LaneGroup(string? EgressIp, IReadOnlyList<Lane> Lanes)
{
    public Lane Primary => Lanes[0];
}

public sealed record LaneSnapshot(
    string Name,
    string Kind,
    string Proxy,
    string? EgressIp,
    LaneStatus Status,
    double Weight,
    int ConsecutiveFailures,
    TimeSpan Latency,
    bool Enabled = true);

public sealed record RegistrySnapshot(
    int TotalLanes,
    int UniqueEgressIps,
    int DuplicateGroups,
    int Healthy,
    int DeadOrCooling,
    IReadOnlyList<LaneSnapshot> Lanes);

/// <summary>一份 lane 运行时状态：配置 + 健康度。</summary>
public sealed class Lane
{
    public LaneConfig Config { get; set; }
    public LaneHealth Health { get; }
    public string Name => Config.Name;
    public Lane(LaneConfig config, LaneHealth? health = null)
    {
        Config = config;
        Health = health ?? new LaneHealth(config.Name);
    }
}

/// <summary>
/// 出口注册表：按出口 IP 归组去重，统一记录健康事件，输出快照。
/// 同一 IP 的多条 lane 只保留一条主用（Primary），其余不派活——这正是"7 条线其实只有 5 个出口"的教训。
/// </summary>
public sealed class LaneRegistry
{
    private readonly object _lock = new();
    private readonly List<Lane> _lanes = new();

    public void Add(LaneConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Name)) throw new ArgumentException("name required");
        lock (_lock)
        {
            if (_lanes.Any(l => l.Config.Name == config.Name))
                throw new InvalidOperationException($"lane {config.Name} already registered");
            _lanes.Add(new Lane(config));
        }
    }

    public Lane? Find(string name)
    {
        lock (_lock) return _lanes.FirstOrDefault(l => l.Config.Name == name);
    }

    public IReadOnlyList<Lane> All
    {
        get { lock (_lock) return _lanes.ToArray(); }
    }

    public IReadOnlyList<Lane> EnabledLanes
    {
        get { lock (_lock) return _lanes.Where(l => l.Config.Enabled).ToArray(); }
    }

    public IReadOnlyList<LaneGroup> Groups
    {
        get
        {
            lock (_lock) return BuildGroups();
        }
    }

    private List<LaneGroup> BuildGroups()
    {
        var enabled = _lanes.Where(l => l.Config.Enabled).ToList();
        var byIp = new Dictionary<string, List<Lane>>();
        foreach (var lane in enabled)
        {
            var ip = lane.Config.EgressIp;
            if (ip is null) continue;
            if (!byIp.TryGetValue(ip, out var list)) byIp[ip] = list = new List<Lane>();
            list.Add(lane);
        }
        // Preserve registration order; first enabled lane per egress IP is Primary.
        var emitted = new HashSet<string>();
        var groups = new List<LaneGroup>();
        foreach (var lane in enabled)
        {
            var ip = lane.Config.EgressIp;
            if (ip is null) { groups.Add(new LaneGroup(null, new[] { lane })); continue; }
            if (!emitted.Add(ip)) continue;
            groups.Add(new LaneGroup(ip, byIp[ip].ToArray()));
        }
        return groups;
    }

    public void SetEgressIp(string name, string ip)
    {
        lock (_lock)
        {
            var lane = _lanes.FirstOrDefault(l => l.Config.Name == name)
                       ?? throw new KeyNotFoundException(name);
            lane.Config = lane.Config with { EgressIp = ip };
        }
    }

    public void RecordSuccess(string name, TimeSpan now, TimeSpan latency, double bytesPerSecond = 0)
    {
        var lane = Find(name) ?? throw new KeyNotFoundException(name);
        lane.Health.RecordSuccess(now, latency, bytesPerSecond);
    }

    public void RecordFailure(string name, TimeSpan now)
    {
        var lane = Find(name) ?? throw new KeyNotFoundException(name);
        lane.Health.RecordFailure(now);
    }

    public RegistrySnapshot Snapshot(TimeSpan now)
    {
        lock (_lock)
        {
            var groups = BuildGroups();
            var ips = groups.Where(g => g.EgressIp != null).Select(g => g.EgressIp!).Distinct().ToList();
            int dupGroups = groups.Count(g => g.EgressIp != null && g.Lanes.Count > 1);
            int healthy = 0, dead = 0;
            var snaps = new List<LaneSnapshot>(_lanes.Count);
            foreach (var l in _lanes)
            {
                var st = l.Health.StatusAt(now);
                if (st is LaneStatus.Healthy or LaneStatus.Unknown) healthy++;
                if (st is LaneStatus.Cooling or LaneStatus.Dead) dead++;
                snaps.Add(new LaneSnapshot(
                    l.Config.Name, l.Config.Kind, l.Config.Proxy, l.Config.EgressIp,
                    st, l.Health.DispatchWeight, l.Health.ConsecutiveFailures, l.Health.Latency,
                    l.Config.Enabled));
            }
            return new RegistrySnapshot(_lanes.Count, ips.Count, dupGroups, healthy, dead, snaps);
        }
    }
}
