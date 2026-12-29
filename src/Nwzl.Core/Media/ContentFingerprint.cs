using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Nwzl.Core.Media;

/// <summary>Deterministic manifest identifier assignment for a scanned media item.</summary>
public sealed record ManifestIdAssignment(
    string RelativePath,
    string ContentKey,
    string Id,
    bool IsDuplicate);

/// <summary>
/// Stable, filename-independent content fingerprinting and duplicate verification helpers.
/// Fingerprints use file size (Int64) plus head/tail samples and are never salted by filename suffixes.
/// </summary>
public static class ContentFingerprint
{
    /// <summary>Head and tail sample window size (1 MiB).</summary>
    public const int SampleSizeBytes = 1024 * 1024;

    /// <summary>Length of the lowercase SHA-1 hex content key and manifest ID.</summary>
    public const int KeyHexLength = 12;

    private const int ReadChunkSize = 64 * 1024;

    /// <summary>
    /// Computes the stable 12-char lowercase SHA-1 hex key from ASCII(fileSize) + first 1 MiB
    /// + (when fileSize &gt; 1 MiB) last 1 MiB. Never inspects filename or path.
    /// </summary>
    public static (string Key, long Size, long MtimeUnix) ComputeContentKey(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var fi = new FileInfo(filePath);
        if (!fi.Exists)
            throw new FileNotFoundException("Cannot fingerprint missing file.", filePath);

        long size = fi.Length;
        long mtimeUnix = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        byte[] sizeBytes = Encoding.ASCII.GetBytes(size.ToString(System.Globalization.CultureInfo.InvariantCulture));
        hash.AppendData(sizeBytes);

        if (size > 0)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(ReadChunkSize);
            try
            {
                using var fs = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    ReadChunkSize,
                    FileOptions.RandomAccess);

                long headToRead = Math.Min(size, SampleSizeBytes);
                AppendExact(fs, hash, headToRead, buffer);

                if (size > SampleSizeBytes)
                {
                    fs.Seek(size - SampleSizeBytes, SeekOrigin.Begin);
                    AppendExact(fs, hash, SampleSizeBytes, buffer);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        string hex = Convert.ToHexStringLower(hash.GetHashAndReset());
        return (hex[..KeyHexLength], size, mtimeUnix);
    }

    /// <summary>
    /// Assigns collision-free manifest IDs across a batch of items.
    /// Items are sorted ordinally by normalized relative path; the first occurrence of a
    /// content key keeps <c>id = contentKey</c>, while later identical-content copies receive
    /// <c>sha1(contentKey + ":" + relativePath)[..12]</c> with <c>IsDuplicate = true</c>.
    /// </summary>
    public static IReadOnlyList<ManifestIdAssignment> AssignManifestIds(
        IEnumerable<(string RelativePath, string ContentKey)> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        var sorted = items
            .Select(x => (Rel: NormalizeRelativePath(x.RelativePath), Key: x.ContentKey))
            .OrderBy(x => x.Rel, StringComparer.Ordinal)
            .ThenBy(x => x.Key, StringComparer.Ordinal)
            .ToList();

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ManifestIdAssignment>(sorted.Count);

        foreach (var (rel, key) in sorted)
        {
            bool isDup = !seenKeys.Add(key);
            string id;

            if (!isDup && !usedIds.Contains(key))
            {
                id = key;
            }
            else
            {
                id = ShortSha1($"{key}:{rel}");
                int salt = 1;
                while (usedIds.Contains(id))
                {
                    id = ShortSha1($"{key}:{rel}:{salt}");
                    salt++;
                }
            }

            usedIds.Add(id);
            result.Add(new ManifestIdAssignment(rel, key, id, isDup));
        }

        return result;
    }

    /// <summary>Computes the full lowercase SHA-256 hex digest of a file asynchronously.</summary>
    public static async Task<string> ComputeFullSha256Async(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        byte[] digest = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>
    /// Fast exact-content comparison: checks path equality, file length (Int64),
    /// sample content key, and only computes full SHA-256 when size and sample key match.
    /// </summary>
    public static async Task<bool> ContentMatchAsync(string pathA, string pathB, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pathA);
        ArgumentException.ThrowIfNullOrWhiteSpace(pathB);

        StringComparison pathCmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(Path.GetFullPath(pathA), Path.GetFullPath(pathB), pathCmp))
            return File.Exists(pathA);

        var fiA = new FileInfo(pathA);
        var fiB = new FileInfo(pathB);
        if (!fiA.Exists || !fiB.Exists) return false;
        if (fiA.Length != fiB.Length) return false;
        if (fiA.Length == 0) return true;

        var keyA = ComputeContentKey(pathA);
        var keyB = ComputeContentKey(pathB);
        if (!string.Equals(keyA.Key, keyB.Key, StringComparison.Ordinal))
            return false;

        string shaA = await ComputeFullSha256Async(pathA, ct).ConfigureAwait(false);
        string shaB = await ComputeFullSha256Async(pathB, ct).ConfigureAwait(false);
        return string.Equals(shaA, shaB, StringComparison.Ordinal);
    }

    public static string NormalizeRelativePath(string path)
        => (path ?? "").Replace('\\', '/').TrimStart('/');

    internal static string ShortSha1(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        byte[] digest = SHA1.HashData(bytes);
        return Convert.ToHexStringLower(digest)[..KeyHexLength];
    }

    private static void AppendExact(Stream stream, IncrementalHash hash, long bytesToRead, byte[] buffer)
    {
        long remaining = bytesToRead;
        while (remaining > 0)
        {
            int chunk = (int)Math.Min(remaining, buffer.Length);
            int read = stream.Read(buffer, 0, chunk);
            if (read <= 0)
                throw new EndOfStreamException($"Unexpected end of file while hashing ({remaining} bytes remaining).");
            hash.AppendData(buffer, 0, read);
            remaining -= read;
        }
    }
}
