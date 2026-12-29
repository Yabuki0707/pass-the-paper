namespace Nwzl.Core.Download;

public sealed record DownloadProgress(
    long BytesDone,
    long TotalBytes,
    int DoneBlocks,
    int TotalBlocks,
    double BytesPerSecond)
{
    public double Percent => TotalBytes <= 0 ? 0 : Math.Min(1.0, (double)BytesDone / TotalBytes);
}

/// <summary>写入目标：生产环境是随机读写的 FileStream，测试里可以用内存数组。</summary>
public interface IBlockTarget : IDisposable
{
    void WriteAt(long offset, ReadOnlySpan<byte> data);
    void Flush();
}

public sealed class FileBlockTarget : IBlockTarget
{
    private readonly FileStream _fs;
    private readonly object _lock = new();

    public FileBlockTarget(string path, long size)
    {
        var mode = File.Exists(path) ? FileMode.Open : FileMode.Create;
        _fs = new FileStream(path, mode, FileAccess.ReadWrite, FileShare.Read);
        if (_fs.Length != size)
        {
            _fs.SetLength(0);
            _fs.SetLength(size);
        }
    }

    public void WriteAt(long offset, ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            _fs.Seek(offset, SeekOrigin.Begin);
            _fs.Write(data);
        }
    }

    public void Flush()
    {
        lock (_lock) _fs.Flush(true);
    }

    public void Dispose() => _fs.Dispose();
}

public sealed class MemoryBlockTarget : IBlockTarget
{
    private readonly byte[] _buf;
    public MemoryBlockTarget(byte[] buf) => _buf = buf;
    public void WriteAt(long offset, ReadOnlySpan<byte> data) => data.CopyTo(_buf.AsSpan((int)offset));
    public void Flush() { }
    public void Dispose() { }
}
