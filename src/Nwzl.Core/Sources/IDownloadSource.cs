using System.Security.Cryptography;
using System.Text;

namespace Nwzl.Core.Sources;

/// <summary>
/// Describes a downloadable item passed into an <see cref="IDownloadSource"/>.
/// </summary>
public sealed record SourceItem(
    string Id,
    string Name,
    long Size,
    string? SourceName = null,
    string[]? Ancestors = null,
    string? RawInput = null,
    string? ShareId = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    /// <summary>
    /// Creates a <see cref="SourceItem"/> from a raw URL string with a deterministic filesystem-safe ID.
    /// Leave <paramref name="name"/> empty to let the source populate it from server headers or the resolved URL.
    /// </summary>
    public static SourceItem FromUrl(string url, string? name = null, string? sourceName = null, long size = 0)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new ArgumentException("URL must not be empty.", nameof(url));
        string trimmed = url.Trim();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        string id = "url-" + Convert.ToHexString(hash)[..16].ToLowerInvariant();
        return new SourceItem(
            Id: id,
            Name: name?.Trim() ?? "",
            Size: Math.Max(0, size),
            SourceName: sourceName,
            RawInput: trimmed);
    }
}

/// <summary>
/// Concrete HTTP download target resolved from an <see cref="IDownloadSource"/>.
/// </summary>
public sealed record ResolvedDownload(
    string Url,
    string FileName,
    long Size,
    IReadOnlyDictionary<string, string>? Headers = null,
    bool SupportsRange = true,
    string? Handle = null,
    DateTimeOffset? ExpiresAt = null);

/// <summary>
/// Pluggable download source abstraction that resolves inputs into concrete HTTP downloads
/// compatible with the multi-lane block downloader pipeline.
/// </summary>
public interface IDownloadSource
{
    /// <summary>Unique source identifier (e.g. "pikpak", "direct", or a configured resolver name).</summary>
    string Name { get; }

    /// <summary>Source category (e.g. "pikpak", "direct", "external").</summary>
    string Kind { get; }

    /// <summary>Returns true when this source can handle the given raw input (URL, share link, etc.).</summary>
    bool CanHandle(string input);

    /// <summary>Resolves the item into a concrete downloadable URL and metadata.</summary>
    Task<ResolvedDownload> ResolveAsync(SourceItem item, CancellationToken ct = default);

    /// <summary>Refreshes an expired URL when supported; returns null when unavailable.</summary>
    Task<ResolvedDownload?> RefreshAsync(SourceItem item, ResolvedDownload previous, CancellationToken ct = default)
        => Task.FromResult<ResolvedDownload?>(null);

    /// <summary>Releases any temporary remote resource created during resolution (best-effort).</summary>
    Task ReleaseAsync(SourceItem item, ResolvedDownload resolved, CancellationToken ct = default)
        => Task.CompletedTask;
}
