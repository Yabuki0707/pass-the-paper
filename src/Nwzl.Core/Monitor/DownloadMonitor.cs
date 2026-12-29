using System.Text.Json;
using Nwzl.Core.Download;
using Nwzl.Core.Lanes;

namespace Nwzl.Core.Monitor;

public sealed record LaneMetric(
    string Name,
    long Bytes,
    double BytesPerSecond,
    string Status,
    double Weight,
    bool? ProbeOk = null);

public sealed record FailedFileInfo(
    string FileId,
    string Name,
    int? ErrorCode = null,
    string? Error = null);

public sealed record MonitorEvent(
    DateTimeOffset At,
    string Level,
    string Message,
    string? Lane = null,
    string? Event = null,
    string? FileId = null,
    int? ErrorCode = null);

public sealed record MonitorSnapshot
{
    public string State { get; init; } = "idle";
    public string? CurrentFile { get; init; }
    public long TotalBytes { get; init; }
    public long BytesDone { get; init; }
    public double Percent { get; init; }
    public double TotalBytesPerSecond { get; init; }
    public int DoneBlocks { get; init; }
    public int TotalBlocks { get; init; }
    public long TotalBytesAllTime { get; init; }
    public int FilesDone { get; init; }
    public int FilesTotal { get; init; }
    public IReadOnlyList<LaneMetric> Lanes { get; init; } = Array.Empty<LaneMetric>();
    public IReadOnlyList<MonitorEvent> RecentEvents { get; init; } = Array.Empty<MonitorEvent>();
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.Now;

    // Optional agent telemetry fields (backward-compatible defaults)
    public int Pid { get; init; }
    public string? BuildVersion { get; init; }
    public string? AccountMasked { get; init; }
    public long? QuotaUsedBytes { get; init; }
    public long? QuotaLimitBytes { get; init; }
    public int? LastErrorCode { get; init; }
    public double? EtaSeconds { get; init; }
    public double? StalledSeconds { get; init; }
    public int FilesFailed { get; init; }
    public int FilesSkipped { get; init; }
    public IReadOnlyList<FailedFileInfo> FailedFiles { get; init; } = Array.Empty<FailedFileInfo>();
    public DateTimeOffset? UpdatedAtUtc { get; init; }
}

/// <summary>Append structured monitor events as JSONL for live tailing by humans or agents.</summary>
public sealed class EventLog
{
    private readonly object _lock = new();
    public string Path { get; }

    public EventLog(string path)
    {
        Path = path;
        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    public void Write(
        string level,
        string message,
        string? lane = null,
        string? eventType = null,
        string? fileId = null,
        int? errorCode = null)
    {
        var ev = new MonitorEvent(DateTimeOffset.Now, level, message, lane, eventType, fileId, errorCode);
        string line = JsonSerializer.Serialize(ev, JsonOpts) + "\n";
        lock (_lock) File.AppendAllText(Path, line);
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

/// <summary>Thread-safe live download state aggregator for status.json, CLI, and agents.</summary>
public sealed class DownloadMonitor
{
    private static readonly string? AssemblyVersion =
        typeof(DownloadMonitor).Assembly.GetName().Version?.ToString();

    private readonly object _lock = new();
    private readonly Func<DateTimeOffset> _nowUtc;
    private readonly Dictionary<string, SpeedMeter> _laneMeters = new();
    private readonly Dictionary<string, (LaneStatus Status, double Weight)> _laneStatus = new();
    private readonly Dictionary<string, bool> _laneProbeOk = new();
    private readonly Dictionary<string, FailedFileInfo> _failedFiles = new();
    private readonly Queue<MonitorEvent> _events = new();
    private readonly List<MonitorEvent> _allEvents = new();
    private EventLog? _eventLog;

    private string _state = "idle";
    private string? _currentFile;
    private long _totalBytes;
    private long _bytesDone;
    private int _doneBlocks;
    private int _totalBlocks;
    private int _filesDone;
    private int _filesTotal;
    private int _filesFailed;
    private int _filesSkipped;
    private long _allTimeBytes;
    private string? _accountMasked;
    private long? _quotaUsedBytes;
    private long? _quotaLimitBytes;
    private int? _lastErrorCode;
    private DateTimeOffset? _lastProgressUtc;

    public DownloadMonitor(Func<DateTimeOffset>? nowUtc = null)
    {
        _nowUtc = nowUtc ?? (() => DateTimeOffset.UtcNow);
    }

    public void AttachEventLog(EventLog log) => _eventLog = log;

    public void Event(
        string level,
        string message,
        string? lane = null,
        string? eventType = null,
        string? fileId = null,
        int? errorCode = null)
    {
        var now = _nowUtc();
        var ev = new MonitorEvent(now.ToLocalTime(), level, message, lane, eventType, fileId, errorCode);
        lock (_lock)
        {
            _events.Enqueue(ev);
            while (_events.Count > 200) _events.Dequeue();
            _allEvents.Add(ev);
            if (_allEvents.Count > 2000) _allEvents.RemoveRange(0, _allEvents.Count - 2000);
            if (errorCode.HasValue) _lastErrorCode = errorCode;
        }
        _eventLog?.Write(level, message, lane, eventType, fileId, errorCode);
    }

    public void SetState(string state)
    {
        lock (_lock) _state = state;
    }

    public void SetAccountMasked(string? accountMasked)
    {
        lock (_lock) _accountMasked = accountMasked;
    }

    public void SetQuota(long usedBytes, long limitBytes)
    {
        lock (_lock)
        {
            _quotaUsedBytes = usedBytes;
            _quotaLimitBytes = limitBytes;
        }
    }

    public void SetLastErrorCode(int? errorCode)
    {
        lock (_lock) _lastErrorCode = errorCode;
    }

    public void SetFile(string name, long totalBytes)
    {
        lock (_lock)
        {
            _currentFile = name;
            _totalBytes = totalBytes;
            _bytesDone = 0;
            _doneBlocks = 0;
            _totalBlocks = 0;
            _state = "downloading";
            _lastProgressUtc = _nowUtc();
        }
    }

    public void SetTotals(int filesDone, int filesTotal)
    {
        lock (_lock)
        {
            _filesDone = filesDone;
            _filesTotal = filesTotal;
        }
    }

    public void SetFileCounts(int filesDone, int filesTotal, int filesFailed, int filesSkipped)
    {
        lock (_lock)
        {
            _filesDone = filesDone;
            _filesTotal = filesTotal;
            _filesFailed = filesFailed;
            _filesSkipped = filesSkipped;
        }
    }

    public void RecordFailedFile(string fileId, string name, int? errorCode = null, string? error = null)
    {
        lock (_lock)
        {
            _failedFiles[fileId] = new FailedFileInfo(fileId, name, errorCode, error);
            if (errorCode.HasValue) _lastErrorCode = errorCode;
        }
    }

    public void ClearFailedFile(string fileId)
    {
        lock (_lock) _failedFiles.Remove(fileId);
    }

    public void ReportProgress(long bytesDone, long totalBytes, int doneBlocks, int totalBlocks)
    {
        lock (_lock)
        {
            if (bytesDone > _bytesDone || !_lastProgressUtc.HasValue)
                _lastProgressUtc = _nowUtc();
            _bytesDone = bytesDone;
            _totalBytes = totalBytes;
            _doneBlocks = doneBlocks;
            _totalBlocks = totalBlocks;
        }
    }

    public void RegisterLane(string name)
    {
        lock (_lock)
            if (!_laneMeters.ContainsKey(name)) _laneMeters[name] = new SpeedMeter();
    }

    public void SetLaneState(string name, LaneStatus status, double weight)
    {
        lock (_lock) _laneStatus[name] = (status, weight);
    }

    public LaneStatus GetLaneStatus(string name)
    {
        lock (_lock)
            return _laneStatus.TryGetValue(name, out var st) ? st.Status : LaneStatus.Unknown;
    }

    public void SetLaneProbeOk(string name, bool ok)
    {
        lock (_lock) _laneProbeOk[name] = ok;
    }

    public void AddLaneBytes(string name, long bytes, TimeSpan at)
    {
        lock (_lock)
        {
            if (!_laneMeters.TryGetValue(name, out var m))
                _laneMeters[name] = m = new SpeedMeter();
            m.Add(bytes, at);
        }
    }

    public void AddAllTimeBytes(long bytes)
    {
        if (bytes <= 0) return;
        lock (_lock)
        {
            _allTimeBytes += bytes;
            _lastProgressUtc = _nowUtc();
        }
    }

    public MonitorSnapshot Snapshot()
    {
        lock (_lock)
        {
            var nowUtc = _nowUtc();
            var lanes = _laneMeters.Select(kv =>
            {
                _laneStatus.TryGetValue(kv.Key, out var st);
                bool? probeOk = _laneProbeOk.TryGetValue(kv.Key, out var p) ? p : null;
                return new LaneMetric(kv.Key, kv.Value.Total, kv.Value.BytesPerSecond,
                    st.Status.ToString(), st.Weight, probeOk);
            }).ToList();

            double totalSpeed = lanes.Sum(l => l.BytesPerSecond);
            double? etaSeconds = _totalBytes > _bytesDone && totalSpeed > 0
                ? Math.Round((_totalBytes - _bytesDone) / totalSpeed, 1)
                : null;
            double? stalledSeconds = string.Equals(_state, "downloading", StringComparison.OrdinalIgnoreCase) && _lastProgressUtc.HasValue
                ? Math.Max(0, Math.Round((nowUtc - _lastProgressUtc.Value).TotalSeconds, 1))
                : null;

            return new MonitorSnapshot
            {
                State = _state,
                CurrentFile = _currentFile,
                TotalBytes = _totalBytes,
                BytesDone = _bytesDone,
                Percent = _totalBytes <= 0 ? 0 : Math.Min(1.0, (double)_bytesDone / _totalBytes),
                TotalBytesPerSecond = totalSpeed,
                DoneBlocks = _doneBlocks,
                TotalBlocks = _totalBlocks,
                TotalBytesAllTime = _allTimeBytes,
                FilesDone = _filesDone,
                FilesTotal = _filesTotal,
                Lanes = lanes,
                RecentEvents = _events.TakeLast(20).ToArray(),
                UpdatedAt = nowUtc.ToLocalTime(),
                Pid = Environment.ProcessId,
                BuildVersion = AssemblyVersion,
                AccountMasked = _accountMasked,
                QuotaUsedBytes = _quotaUsedBytes,
                QuotaLimitBytes = _quotaLimitBytes,
                LastErrorCode = _lastErrorCode,
                EtaSeconds = etaSeconds,
                StalledSeconds = stalledSeconds,
                FilesFailed = _filesFailed,
                FilesSkipped = _filesSkipped,
                FailedFiles = _failedFiles.Values.ToArray(),
                UpdatedAtUtc = nowUtc,
            };
        }
    }

    public string SnapshotJson() => JsonSerializer.Serialize(Snapshot(), JsonOpts);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
