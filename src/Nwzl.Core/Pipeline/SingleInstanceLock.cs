using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Nwzl.Core.Common;

namespace Nwzl.Core.Pipeline;

public sealed record LockRecord(int Pid, string? ProcessName, DateTimeOffset? StartedAtUtc);

public sealed record LockInspection(
    int Pid,
    string? ProcessName,
    DateTimeOffset? StartedAtUtc,
    bool IsAlive,
    bool IsStale,
    bool IsLegacyFormat);

/// <summary>
/// Single-instance lock: combines an in-process registry (needed on Unix where FileShare.Read / flock
/// can allow re-entry from the same process) with an exclusive writer handle on &lt;dir&gt;/nwzl.lock
/// storing structured JSON metadata (pid, processName, startedAtUtc). Also parses legacy plain-PID
/// lock files and detects stale/reused PIDs via ProcessProbe.
/// </summary>
public sealed class SingleInstanceLock : IDisposable
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly ConcurrentDictionary<string, byte> HeldInProcess =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly FileStream _stream;
    private readonly string _fullPath;
    private int _disposed;
    public string Path { get; }

    private SingleInstanceLock(FileStream stream, string path, string fullPath)
    {
        _stream = stream;
        Path = path;
        _fullPath = fullPath;
    }

    public static SingleInstanceLock? TryAcquire(string path, params string[] expectedProcessNames)
    {
        string fullPath = System.IO.Path.GetFullPath(path);
        if (!HeldInProcess.TryAdd(fullPath, 0))
            return null;

        try
        {
            var dir = System.IO.Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            try
            {
                string existing = ReadAllText(fs);
                if (!string.IsNullOrWhiteSpace(existing))
                {
                    var (record, _) = ParseLockContent(existing);
                    if (record is not null && record.Pid > 0 && record.Pid != Environment.ProcessId)
                    {
                        var names = ResolveExpectedNames(record, expectedProcessNames);
                        if (ProcessProbe.IsProcessAlive(record.Pid, names))
                        {
                            fs.Dispose();
                            HeldInProcess.TryRemove(fullPath, out _);
                            return null;
                        }
                    }
                }

                string? currentProcName = ProcessProbe.TryGetProcessName(Environment.ProcessId);
                var payload = new LockRecord(Environment.ProcessId, currentProcName, DateTimeOffset.UtcNow);
                string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                });
                byte[] bytes = Utf8NoBom.GetBytes(json);

                fs.Position = 0;
                fs.SetLength(0);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
                return new SingleInstanceLock(fs, path, fullPath);
            }
            catch
            {
                fs.Dispose();
                throw;
            }
        }
        catch (IOException)
        {
            HeldInProcess.TryRemove(fullPath, out _);
            return null;
        }
        catch
        {
            HeldInProcess.TryRemove(fullPath, out _);
            throw;
        }
    }

    /// <summary>Inspect a lock file (JSON or legacy plain-PID) without acquiring it.</summary>
    public static LockInspection? Inspect(string path, params string[] expectedProcessNames)
    {
        if (!File.Exists(path)) return null;
        string text;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            text = ReadAllText(fs);
        }
        catch
        {
            return null;
        }

        var (record, isLegacy) = ParseLockContent(text);
        if (record is null || record.Pid <= 0)
            return new LockInspection(0, null, null, IsAlive: false, IsStale: true, IsLegacyFormat: isLegacy);

        var names = ResolveExpectedNames(record, expectedProcessNames);
        bool alive = ProcessProbe.IsProcessAlive(record.Pid, names);
        return new LockInspection(record.Pid, record.ProcessName, record.StartedAtUtc,
            IsAlive: alive, IsStale: !alive, IsLegacyFormat: isLegacy);
    }

    private static string[] ResolveExpectedNames(LockRecord record, string[] callerNames)
    {
        if (callerNames.Length > 0) return callerNames;
        return string.IsNullOrWhiteSpace(record.ProcessName)
            ? Array.Empty<string>()
            : new[] { record.ProcessName };
    }

    private static (LockRecord? Record, bool IsLegacy) ParseLockContent(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.Length == 0) return (null, false);

        if (trimmed.StartsWith('{'))
        {
            try
            {
                var rec = JsonSerializer.Deserialize<LockRecord>(trimmed,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                return (rec, false);
            }
            catch
            {
                return (null, false);
            }
        }

        if (int.TryParse(trimmed, out int pid) && pid > 0)
            return (new LockRecord(pid, null, null), true);

        return (null, false);
    }

    private static string ReadAllText(FileStream fs)
    {
        fs.Position = 0;
        using var sr = new StreamReader(fs, Utf8NoBom, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return sr.ReadToEnd();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { _stream.Dispose(); } catch { }
        try { File.Delete(Path); } catch { }
        HeldInProcess.TryRemove(_fullPath, out _);
    }
}
