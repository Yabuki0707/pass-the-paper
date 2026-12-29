using System.Diagnostics;
using Nwzl.Core.Pipeline;

namespace Nwzl.Core.Tests;

public class SingleInstanceLockTests
{
    [Fact]
    public void First_acquire_succeeds_second_fails_while_held()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "nwzl.lock");
        using var l1 = SingleInstanceLock.TryAcquire(path);
        Assert.NotNull(l1);
        using var l2 = SingleInstanceLock.TryAcquire(path);
        Assert.Null(l2);
    }

    [Fact]
    public void Lock_is_released_on_dispose()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "nwzl.lock");
        var l1 = SingleInstanceLock.TryAcquire(path);
        Assert.NotNull(l1);
        l1!.Dispose();
        using var l2 = SingleInstanceLock.TryAcquire(path);
        Assert.NotNull(l2);
    }

    [Fact]
    public void Lock_file_contains_structured_json_with_pid()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "nwzl.lock");
        using var l1 = SingleInstanceLock.TryAcquire(path);
        Assert.NotNull(l1);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs);
        string text = sr.ReadToEnd();
        Assert.Contains(Environment.ProcessId.ToString(), text);
        Assert.Contains("\"processName\"", text);
        Assert.Contains("\"startedAtUtc\"", text);
    }

    [Fact]
    public void Stale_dead_pid_lock_is_reclaimed()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "nwzl.lock");
        File.WriteAllText(path, """{"pid":999999,"processName":"nwzl","startedAtUtc":"2026-01-01T00:00:00Z"}""");

        var info = SingleInstanceLock.Inspect(path);
        Assert.NotNull(info);
        Assert.True(info!.IsStale);
        Assert.False(info.IsLegacyFormat);

        using var lockObj = SingleInstanceLock.TryAcquire(path);
        Assert.NotNull(lockObj);
    }

    [Fact]
    public void Reused_pid_with_mismatched_process_name_is_treated_as_stale()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "nwzl.lock");
        int otherPid = Environment.ProcessId;
        File.WriteAllText(path, $$"""{"pid":{{otherPid}},"processName":"definitely-not-this-app","startedAtUtc":"2026-01-01T00:00:00Z"}""");

        var info = SingleInstanceLock.Inspect(path);
        Assert.NotNull(info);
        Assert.True(info!.IsStale);
        Assert.False(info.IsAlive);

        // Also test TryAcquire with a live PID whose recorded name does not match.
        var other = Process.GetProcesses().FirstOrDefault(p => p.Id != Environment.ProcessId && p.Id > 4);
        if (other is not null)
        {
            using (other)
            {
                File.WriteAllText(path, $$"""{"pid":{{other.Id}},"processName":"definitely-not-this-app","startedAtUtc":"2026-01-01T00:00:00Z"}""");
                using var acquired = SingleInstanceLock.TryAcquire(path);
                Assert.NotNull(acquired);
            }
        }
    }

    [Fact]
    public void Inspect_reads_legacy_plain_pid_lock_file()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "nwzl.lock");
        File.WriteAllText(path, Environment.ProcessId.ToString());

        var info = SingleInstanceLock.Inspect(path);
        Assert.NotNull(info);
        Assert.True(info!.IsLegacyFormat);
        Assert.True(info.IsAlive);
        Assert.False(info.IsStale);
    }
}
