using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nwzl.Core.Download;

/// <summary>
/// 单个文件的断点状态，磁盘格式与旧 multi_dl.py 完全兼容：
/// {"size":..., "blockSize":..., "done":[...]}，文件名 &lt;dest&gt;.dlstate.json。
/// 线程安全：所有变更都在内部锁内完成。
/// </summary>
public sealed class DownloadState
{
    private readonly object _lock = new();
    private readonly SortedSet<int> _done = new();

    public long Size { get; private init; }
    public int BlockSize { get; private init; }
    public int BlockCount { get; private init; }
    public int TotalBytesDone => _done.Count * BlockSize; // 仅用于进度估算，最后一块可能不足

    public IReadOnlyList<int> Done
    {
        get { lock (_lock) return _done.ToArray(); }
    }

    public IReadOnlyList<int> Pending
    {
        get
        {
            lock (_lock)
            {
                var set = new HashSet<int>(_done);
                var list = new List<int>(BlockCount);
                for (int i = 0; i < BlockCount; i++)
                    if (!set.Contains(i)) list.Add(i);
                return list;
            }
        }
    }

    public int DoneCount { get { lock (_lock) return _done.Count; } }
    public bool IsComplete { get { lock (_lock) return _done.Count == BlockCount; } }

    public bool IsDone(int index)
    {
        lock (_lock) return _done.Contains(index);
    }

    public static DownloadState Create(long size, int totalConns)
    {
        if (size <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        int bs = BlockPlanner.BlockSizeFor(size, totalConns);
        return new DownloadState
        {
            Size = size,
            BlockSize = bs,
            BlockCount = BlockPlanner.BlockCount(size, bs),
        };
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private sealed class Wire
    {
        public long Size { get; set; }
        public int BlockSize { get; set; }
        public List<int>? Done { get; set; }
    }

    /// <summary>读取旧格式；文件缺失、损坏或 size 不匹配返回 null。</summary>
    public static DownloadState? Load(string path, long expectedSize)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = File.OpenRead(path);
            var w = JsonSerializer.Deserialize<Wire>(fs, JsonOpts);
            if (w is null || w.Size != expectedSize || w.BlockSize <= 0) return null;
            int count = BlockPlanner.BlockCount(w.Size, w.BlockSize);
            var st = new DownloadState
            {
                Size = w.Size,
                BlockSize = w.BlockSize,
                BlockCount = count,
            };
            foreach (int i in w.Done ?? new List<int>())
                if (i >= 0 && i < count) st._done.Add(i);
            return st;
        }
        catch
        {
            return null;
        }
    }

    public void MarkDone(int index)
    {
        if (index < 0 || index >= BlockCount) throw new ArgumentOutOfRangeException(nameof(index));
        lock (_lock) _done.Add(index);
    }

    private readonly object _saveLock = new();

    public void Save(string path)
    {
        // 保存循环与主线程（失败/链接过期分支）可能同时 Save 同一状态文件：
        // 同一个 .tmp 被两个写者打开会报「being used by another process」，这里串行化。
        lock (_saveLock)
        {
            int[] snapshot;
            lock (_lock) snapshot = _done.ToArray();
            var wire = new Wire { Size = Size, BlockSize = BlockSize, Done = snapshot.ToList() };
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(wire, JsonOpts));
            File.Move(tmp, path, overwrite: true);
        }
    }
}
