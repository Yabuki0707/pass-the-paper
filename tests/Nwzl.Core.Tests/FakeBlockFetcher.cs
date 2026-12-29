using Nwzl.Core.Download;
using Nwzl.Core.Lanes;

namespace Nwzl.Core.Tests;

/// <summary>内存版 fetcher：BeforeFetch 可注入失败，验证调度器行为。</summary>
public sealed class FakeBlockFetcher : IBlockFetcher
{
    public List<string> Calls { get; } = new();
    /// <summary>参数: (laneName, blockIndex, blockLength)。抛 FetchException 模拟失败。</summary>
    public Action<string, int, int>? BeforeFetch { get; set; }
    public int ChunkSize { get; set; } = 65536;

    public Task FetchAsync(string url, Lane lane, long start, long end,
        Action<ReadOnlyMemory<byte>> onChunk, CancellationToken ct)
    {
        int block = (int)(start / 262144); // 测试都用 256KiB 块
        int len = (int)(end - start + 1);
        lock (Calls) Calls.Add($"{lane.Name}:{start}-{end}");
        BeforeFetch?.Invoke(lane.Name, block, len);

        long sent = 0;
        while (sent < len)
        {
            ct.ThrowIfCancellationRequested();
            int n = (int)Math.Min(ChunkSize, len - sent);
            onChunk(new byte[n]);
            sent += n;
        }
        return Task.CompletedTask;
    }

    public void Dispose() { }
}
