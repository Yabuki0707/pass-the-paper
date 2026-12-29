using System.Text;

namespace Nwzl.Core.Pipeline;

/// <summary>Monospace status summary showing progress, failed count, ETA, stalled time, masked account, and lanes.</summary>
public static class StatusReport
{
    public static string Render(Monitor.MonitorSnapshot s)
    {
        var sb = new StringBuilder();
        var header = new StringBuilder();
        header.Append($"state={s.State} files={s.FilesDone}/{s.FilesTotal} failed={s.FilesFailed}");
        if (s.FilesSkipped > 0) header.Append($" skipped={s.FilesSkipped}");
        if (!string.IsNullOrEmpty(s.AccountMasked)) header.Append($" account={s.AccountMasked}");
        if (s.LastErrorCode.HasValue) header.Append($" lastErr={s.LastErrorCode.Value}");
        if (s.EtaSeconds.HasValue) header.Append($" eta={FormatDuration(s.EtaSeconds.Value)}");
        if (s.StalledSeconds is > 0) header.Append($" stalled={s.StalledSeconds.Value:0}s");
        sb.AppendLine(header.ToString());

        sb.AppendLine($"  file={s.CurrentFile ?? "-"} {s.Percent * 100:0.0}% " +
                      $"({s.BytesDone}/{s.TotalBytes}) speed={Download.SpeedMeter.FormatBytes((long)s.TotalBytesPerSecond)}/s");

        if (s.QuotaLimitBytes is > 0)
            sb.AppendLine($"  quota={Download.SpeedMeter.FormatBytes(s.QuotaUsedBytes ?? 0)}/{Download.SpeedMeter.FormatBytes(s.QuotaLimitBytes.Value)}");

        foreach (var l in s.Lanes)
        {
            string probe = l.ProbeOk.HasValue ? (l.ProbeOk.Value ? " probe=ok" : " probe=fail") : "";
            sb.AppendLine($"  lane {l.Name,-16} {l.BytesPerSecond / 1048576.0,6:0.00} MiB/s  status={l.Status} weight={l.Weight:0.00} bytes={l.Bytes}{probe}");
        }

        foreach (var f in s.FailedFiles.Take(5))
        {
            string code = f.ErrorCode.HasValue ? $" code={f.ErrorCode.Value}" : "";
            sb.AppendLine($"  failed {f.FileId} {f.Name}{code}: {f.Error ?? "-"}");
        }
        return sb.ToString();
    }

    private static string FormatDuration(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds)) return "-";
        var ts = TimeSpan.FromSeconds(seconds);
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}h{ts.Minutes:00}m";
        if (ts.TotalMinutes >= 1) return $"{ts.Minutes}m{ts.Seconds:00}s";
        return $"{ts.Seconds}s";
    }
}
