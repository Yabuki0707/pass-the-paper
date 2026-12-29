using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Nwzl.Core.Common;

/// <summary>Crash-safe atomic file writer: write unique temp file, flush to disk, then replace target.</summary>
public static class AtomicFile
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static readonly JsonSerializerOptions DefaultJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static void WriteAllText(string path, string content, Encoding? encoding = null)
    {
        var enc = encoding ?? Utf8NoBom;
        byte[] preamble = enc.GetPreamble();
        byte[] body = enc.GetBytes(content);
        if (preamble.Length == 0)
        {
            WriteAllBytes(path, body);
            return;
        }
        byte[] combined = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, combined, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, combined, preamble.Length, body.Length);
        WriteAllBytes(path, combined);
    }

    public static void WriteJson<T>(string path, T value, JsonSerializerOptions? options = null)
    {
        var json = JsonSerializer.Serialize(value, options ?? DefaultJsonOptions);
        WriteAllText(path, json, Utf8NoBom);
    }

    public static void WriteAllBytes(string path, byte[] bytes)
    {
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tmp = $"{full}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            MoveWithRetry(tmp, full);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    private static void MoveWithRetry(string tmp, string target)
    {
        const int maxAttempts = 5;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(tmp, target, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                Thread.Sleep(25 * attempt);
            }
            catch (UnauthorizedAccessException) when (attempt < maxAttempts)
            {
                Thread.Sleep(25 * attempt);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of abandoned temp file.
        }
    }
}
