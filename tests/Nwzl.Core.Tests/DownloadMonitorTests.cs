using Nwzl.Core.Monitor;

namespace Nwzl.Core.Tests;

public class DownloadMonitorTests
{
    [Fact]
    public void Fresh_monitor_reports_idle_snapshot()
    {
        var m = new DownloadMonitor();
        var s = m.Snapshot();
        Assert.Equal("idle", s.State);
        Assert.Null(s.CurrentFile);
        Assert.Empty(s.Lanes);
    }

    [Fact]
    public void File_progress_is_reflected_in_snapshot()
    {
        var m = new DownloadMonitor();
        m.SetFile("a.mp4", 1000);
        m.ReportProgress(400, 1000, 1, 4);
        var s = m.Snapshot();
        Assert.Equal("downloading", s.State);
        Assert.Equal("a.mp4", s.CurrentFile);
        Assert.Equal(400, s.BytesDone);
        Assert.Equal(0.4, s.Percent, 3);
    }

    [Fact]
    public void Lane_bytes_produce_per_lane_speed()
    {
        var m = new DownloadMonitor();
        m.RegisterLane("l1");
        m.AddLaneBytes("l1", 1_000_000, TimeSpan.FromSeconds(0));
        m.AddLaneBytes("l1", 1_000_000, TimeSpan.FromSeconds(2));
        var lane = m.Snapshot().Lanes.Single();
        Assert.Equal(1_000_000, lane.BytesPerSecond, 0);
    }

    [Fact]
    public void Aggregate_speed_sums_lanes()
    {
        var m = new DownloadMonitor();
        m.RegisterLane("l1");
        m.RegisterLane("l2");
        m.AddLaneBytes("l1", 2_000_000, TimeSpan.Zero);
        m.AddLaneBytes("l1", 2_000_000, TimeSpan.FromSeconds(2));
        m.AddLaneBytes("l2", 1_000_000, TimeSpan.Zero);
        m.AddLaneBytes("l2", 1_000_000, TimeSpan.FromSeconds(2));
        // l1: 4MB / 2s = 2MB/s; l2: 2MB / 2s = 1MB/s
        Assert.Equal(3_000_000, m.Snapshot().TotalBytesPerSecond, 0);
    }

    [Fact]
    public void Events_are_appended_and_ordered()
    {
        var m = new DownloadMonitor();
        m.Event("INFO", "started");
        m.Event("WARN", "lane cooling", lane: "l1");
        var ev = m.Snapshot().RecentEvents;
        Assert.Equal(2, ev.Count);
        Assert.Equal("lane cooling", ev[1].Message);
        Assert.Equal("l1", ev[1].Lane);
    }

    [Fact]
    public void Snapshot_roundtrips_to_json()
    {
        var m = new DownloadMonitor();
        m.SetFile("a.mp4", 1000);
        m.ReportProgress(500, 1000, 2, 4);
        m.RegisterLane("l1");
        var json = m.SnapshotJson();
        var s = System.Text.Json.JsonSerializer.Deserialize<MonitorSnapshot>(json,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal("a.mp4", s.CurrentFile);
        Assert.Equal(500, s.BytesDone);
    }

    [Fact]
    public void Event_log_persists_to_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nwzl-mon-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var log = new EventLog(Path.Combine(dir, "events.jsonl"));
            log.Write("INFO", "hello");
            log.Write("ERROR", "boom", lane: "l2", eventType: "file_failed", fileId: "f1", errorCode: 5);
            var lines = File.ReadAllLines(log.Path);
            Assert.Equal(2, lines.Length);
            Assert.Contains("boom", lines[1]);
            Assert.Contains("\"Event\":\"file_failed\"", lines[1]);
            Assert.Contains("\"ErrorCode\":5", lines[1]);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Snapshot_exposes_telemetry_eta_stalled_and_failed_files()
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var m = new DownloadMonitor(() => now);
        m.SetAccountMasked("abcd***");
        m.SetQuota(250, 1000);
        m.SetFile("video.mp4", 1_000_000);
        m.RegisterLane("l1");
        m.AddLaneBytes("l1", 100_000, TimeSpan.Zero);
        m.AddLaneBytes("l1", 100_000, TimeSpan.FromSeconds(2)); // 100,000 B/s
        m.AddAllTimeBytes(200_000);
        m.ReportProgress(200_000, 1_000_000, 1, 5);
        m.SetFileCounts(3, 10, 1, 2);
        m.RecordFailedFile("f9", "bad.mp4", 5, "error 5: file_not_found");

        now = now.AddSeconds(12);
        var s = m.Snapshot();

        Assert.Equal(Environment.ProcessId, s.Pid);
        Assert.Equal("abcd***", s.AccountMasked);
        Assert.Equal(250, s.QuotaUsedBytes);
        Assert.Equal(1000, s.QuotaLimitBytes);
        Assert.Equal(200_000, s.TotalBytesAllTime);
        Assert.Equal(8.0, s.EtaSeconds!.Value, 1);
        Assert.Equal(12.0, s.StalledSeconds!.Value, 1);
        Assert.Equal(1, s.FilesFailed);
        Assert.Equal(2, s.FilesSkipped);
        Assert.Equal(5, s.LastErrorCode);
        Assert.Single(s.FailedFiles);
        Assert.Equal(now, s.UpdatedAtUtc);

        string rendered = Nwzl.Core.Pipeline.StatusReport.Render(s);
        Assert.Contains("failed=1", rendered);
        Assert.Contains("stalled=12s", rendered);
        Assert.Contains("eta=8s", rendered);
        Assert.Contains("account=abcd***", rendered);
    }

    [Fact]
    public void StatusFile_tolerates_malformed_jsonl_lines()
    {
        using var dir = new TempDir();
        string eventsPath = Path.Combine(dir.Path, "events.jsonl");
        File.WriteAllText(eventsPath, """
        {"At":"2026-01-01T00:00:00Z","Level":"INFO","Message":"ok","Event":"supervisor_start"}
        {truncated-json
        {"At":"2026-01-01T00:00:05Z","Level":"ERROR","Message":"fail","Event":"file_failed","FileId":"f1","ErrorCode":5}
        """);

        var events = Nwzl.Core.Pipeline.StatusFile.ReadEvents(eventsPath, 10);

        Assert.Equal(2, events.Length);
        Assert.Equal("supervisor_start", events[0].Event);
        Assert.Equal("file_failed", events[1].Event);
        Assert.Equal(5, events[1].ErrorCode);
    }
}
