using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Nwzl.Core.Common;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut);

/// <summary>Safe process identity checks and deadlock-free async process execution.</summary>
public static class ProcessProbe
{
    public static bool IsProcessAlive(int pid, params string[] expectedNameSubstrings)
    {
        if (pid <= 0) return false;
        try
        {
            using var proc = Process.GetProcessById(pid);
            try
            {
                if (proc.HasExited) return false;
            }
            catch (Win32Exception)
            {
                // Access denied on protected/elevated process: still verify ProcessName safely below.
            }

            if (expectedNameSubstrings.Length == 0) return true;
            string name = proc.ProcessName;
            return expectedNameSubstrings.Any(s => name.Contains(s, StringComparison.OrdinalIgnoreCase));
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            return expectedNameSubstrings.Length == 0;
        }
    }

    public static string? TryGetProcessName(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.HasExited ? null : proc.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    public static async Task<ProcessResult> RunCaptureAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct = default,
        string? workingDirectory = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (!string.IsNullOrWhiteSpace(workingDirectory))
            psi.WorkingDirectory = workingDirectory;
        foreach (string arg in arguments)
            psi.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = psi };
        proc.Start();

        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        bool timedOut = false;
        try
        {
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            timedOut = true;
            TryKillTree(proc);
        }
        catch (OperationCanceledException)
        {
            TryKillTree(proc);
            throw;
        }

        string stdout = await SafeAwaitAsync(stdoutTask).ConfigureAwait(false);
        string stderr = await SafeAwaitAsync(stderrTask).ConfigureAwait(false);
        int exitCode = timedOut ? -1 : proc.ExitCode;
        return new ProcessResult(exitCode, stdout, stderr, timedOut);
    }

    public static async Task<(int ExitCode, byte[] StdOut, string StdErr, bool TimedOut)> RunCaptureBytesAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string arg in arguments)
            psi.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = psi };
        proc.Start();

        using var ms = new MemoryStream();
        Task copyTask = proc.StandardOutput.BaseStream.CopyToAsync(ms, CancellationToken.None);
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        bool timedOut = false;
        try
        {
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            timedOut = true;
            TryKillTree(proc);
        }
        catch (OperationCanceledException)
        {
            TryKillTree(proc);
            throw;
        }

        try { await copyTask.ConfigureAwait(false); } catch { }
        string stderr = await SafeAwaitAsync(stderrTask).ConfigureAwait(false);
        int exitCode = timedOut ? -1 : proc.ExitCode;
        return (exitCode, ms.ToArray(), stderr, timedOut);
    }

    private static void TryKillTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore race on exit.
        }
    }

    private static async Task<string> SafeAwaitAsync(Task<string> task)
    {
        try { return await task.ConfigureAwait(false); }
        catch { return ""; }
    }
}
