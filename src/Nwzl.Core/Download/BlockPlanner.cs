namespace Nwzl.Core.Download;

/// <summary>分片规划：与旧 multi_dl.py 的 block_size_for / block_len 完全一致，保证能续用 .dlstate.json。</summary>
public static class BlockPlanner
{
    public const int MinBlockSize = 256 * 1024;
    public const int MaxBlockSize = 4 * 1024 * 1024;

    public static int BlockSizeFor(long size, int totalConns)
    {
        if (size <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        if (totalConns < 1) totalConns = 1;
        long target = Math.Max(totalConns * 6L, 16);
        long bs = (size + target - 1) / target;
        bs = ((bs + 262143) / 262144) * 262144;
        return (int)Math.Max(MinBlockSize, Math.Min(MaxBlockSize, bs));
    }

    public static int BlockCount(long size, int blockSize)
    {
        if (size < 0) throw new ArgumentOutOfRangeException(nameof(size));
        if (blockSize <= 0) throw new ArgumentOutOfRangeException(nameof(blockSize));
        return (int)((size + blockSize - 1) / blockSize);
    }

    /// <summary>闭区间 [start, end]。</summary>
    public static (long Start, long End) BlockRange(long size, int blockSize, int index)
    {
        long start = (long)index * blockSize;
        if (start >= size) throw new ArgumentOutOfRangeException(nameof(index));
        long end = Math.Min(size, start + blockSize) - 1;
        return (start, end);
    }
}
