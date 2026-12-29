using Nwzl.Core.Lanes;

namespace Nwzl.Core.Download;

/// <summary>Download error classification used by BlockScheduler to retry, cool down a lane, or refresh URL.</summary>
public enum FetchErrorKind
{
    Transient,      // timeout, connection drop — retry on another lane
    ServerError,    // HTTP 500/502/503/504 — transient upstream error, not CDN throttling
    Throttled,      // HTTP 403/429 — immediately cool down this lane
    LinkExpired,    // HTTP 403 desc=11 / 401 — refresh signed URL for the whole file
    RangeMismatch,  // HTTP 416 or mismatched Content-Range
    Fatal,
}

public sealed class FetchException : Exception
{
    public FetchErrorKind Kind { get; }
    public FetchException(FetchErrorKind kind, string message, Exception? inner = null) : base(message, inner)
        => Kind = kind;
}

public sealed class LinkExpiredException : Exception
{
    public LinkExpiredException(string message) : base(message) { }
}

public sealed class BlocksFailedException : Exception
{
    public IReadOnlyList<int> FailedBlocks { get; }
    public BlocksFailedException(IReadOnlyList<int> failed)
        : base($"blocks failed after retries: [{string.Join(",", failed)}]")
        => FailedBlocks = failed;
}

/// <summary>把"取一个字节区间"从调度逻辑里抽出来。真实实现走 HTTP，测试用假实现。</summary>
public interface IBlockFetcher : IDisposable
{
    /// <summary>下载 [start, end]（闭区间）的字节，按块回调 onChunk；回调顺序即字节顺序。</summary>
    Task FetchAsync(string url, Lane lane, long start, long end,
        Action<ReadOnlyMemory<byte>> onChunk, CancellationToken ct);

    /// <summary>下载 [start, end]（闭区间）的字节，并附带自定义请求头。</summary>
    Task FetchAsync(string url, Lane lane, long start, long end,
        IReadOnlyDictionary<string, string>? headers,
        Action<ReadOnlyMemory<byte>> onChunk, CancellationToken ct)
        => FetchAsync(url, lane, start, end, onChunk, ct);

    /// <summary>单流顺序下载（不支持 HTTP Range 时回退使用）。</summary>
    Task FetchStreamAsync(string url, Lane lane,
        IReadOnlyDictionary<string, string>? headers,
        Action<ReadOnlyMemory<byte>> onChunk, CancellationToken ct)
        => throw new FetchException(FetchErrorKind.Fatal, "single-stream download not supported by fetcher");
}
