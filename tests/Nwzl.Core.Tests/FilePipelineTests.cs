using Nwzl.Core.Download;
using Nwzl.Core.Lanes;
using Nwzl.Core.PikPak;
using Nwzl.Core.Pipeline;

namespace Nwzl.Core.Tests;

public sealed class FakePikPakGateway : IPikPakGateway
{
    public Dictionary<string, string> UrlByFileId { get; } = new();
    public List<string> Deleted { get; } = new();
    public List<string> Restored { get; } = new();
    public string? NextOwnId { get; set; } = "own-1";
    public long QuotaLimit { get; set; } = 100_000_000_000;
    public long QuotaUsage { get; set; } = 0;
    public Func<string, Exception?>? OnGetOwnFile { get; set; }

    public Task<string> RestoreAsync(string shareId, string shareFileId, string[] ancestors, CancellationToken ct)
    {
        Restored.Add(shareFileId);
        return Task.FromResult(NextOwnId!);
    }

    public Task<string?> GetUrlAsync(string ownId, long sizeHint, CancellationToken ct)
    {
        if (OnGetOwnFile?.Invoke(ownId) is { } ex) throw ex;
        return Task.FromResult(UrlByFileId.TryGetValue(ownId, out var u) ? u : null);
    }

    public Task DeleteOwnAsync(string ownId, CancellationToken ct)
    {
        Deleted.Add(ownId);
        return Task.CompletedTask;
    }

    public Task<(long Limit, long Usage)> GetQuotaAsync(CancellationToken ct) => Task.FromResult((QuotaLimit, QuotaUsage));
}

public class FilePipelineTests
{
    private static ShareFile F(string id, string name, long size) => new(id, name, size, new[] { "anc" });

    private static LaneRegistry OneLane()
    {
        var r = new LaneRegistry();
        r.Add(new LaneConfig("a", "direct", "", null, 2));
        return r;
    }

    [Fact]
    public async Task Downloads_missing_files_and_marks_done()
    {
        using var dir = new TempDir();
        var gateway = new FakePikPakGateway { NextOwnId = "own-a" };
        gateway.UrlByFileId["own-a"] = "http://dl/a";
        var fetcher = new FakeBlockFetcher();
        var state = new PipelineState(dir.Path);

        var pipeline = new FilePipeline(gateway, fetcher, state, dir.Path, OneLane());
        var results = await pipeline.RunAsync(new[] { F("f1", "a.mp4", 262144 * 2) }, CancellationToken.None);

        Assert.Single(results);
        Assert.Equal(FileOutcome.Done, results[0].Outcome);
        Assert.True(File.Exists(System.IO.Path.Combine(dir.Path, "a.mp4")));
        Assert.Equal(new[] { "own-a" }, gateway.Deleted.ToArray());
        Assert.Equal(new[] { "f1" }, gateway.Restored.ToArray());
    }

    [Fact]
    public async Task Skips_files_already_complete_on_disk()
    {
        using var dir = new TempDir();
        var path = System.IO.Path.Combine(dir.Path, "a.mp4");
        File.WriteAllBytes(path, new byte[262144 * 2]);
        var gateway = new FakePikPakGateway();
        var fetcher = new FakeBlockFetcher();
        var state = new PipelineState(dir.Path);

        var pipeline = new FilePipeline(gateway, fetcher, state, dir.Path, OneLane());
        var results = await pipeline.RunAsync(new[] { F("f1", "a.mp4", 262144 * 2) }, CancellationToken.None);

        Assert.Equal(FileOutcome.Skipped, results[0].Outcome);
        Assert.Empty(gateway.Restored);
        Assert.Empty(fetcher.Calls);
    }

    [Fact]
    public async Task Refreshes_url_when_link_expired_and_retries()
    {
        using var dir = new TempDir();
        var gateway = new FakePikPakGateway { NextOwnId = "own-a" };
        gateway.UrlByFileId["own-a"] = "http://dl/a";
        int calls = 0;
        var fetcher = new FakeBlockFetcher
        {
            BeforeFetch = (_, _, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    throw new FetchException(FetchErrorKind.LinkExpired, "403 desc=11");
            },
        };
        var state = new PipelineState(dir.Path);
        var pipeline = new FilePipeline(gateway, fetcher, state, dir.Path, OneLane());

        var results = await pipeline.RunAsync(new[] { F("f1", "a.mp4", 262144 * 2) }, CancellationToken.None);

        Assert.Equal(FileOutcome.Done, results[0].Outcome);
        Assert.True(calls >= 2);
    }

    [Fact]
    public async Task Quota_error_marks_exhausted_and_stops()
    {
        using var dir = new TempDir();
        var gateway = new FakePikPakGateway
        {
            OnGetOwnFile = _ => new PikPakApiException(3, "quota exceeded", quotaExceeded: true),
        };
        var fetcher = new FakeBlockFetcher();
        var state = new PipelineState(dir.Path);
        var pipeline = new FilePipeline(gateway, fetcher, state, dir.Path, OneLane());

        var results = await pipeline.RunAsync(new[] { F("f1", "a.mp4", 262144 * 2) }, CancellationToken.None);

        Assert.Equal(FileOutcome.QuotaExhausted, results[0].Outcome);
    }

    [Fact]
    public async Task State_persists_ownid_for_resume()
    {
        using var dir = new TempDir();
        var path = System.IO.Path.Combine(dir.Path, "a.mp4");
        // 已有 .dlstate（完成一半）和部分文件
        var ds = DownloadState.Create(262144 * 2, 4);
        ds.MarkDone(0);
        ds.Save(path + ".dlstate.json");
        File.WriteAllBytes(path, new byte[262144 * 2]);

        var gateway = new FakePikPakGateway { NextOwnId = "own-a" };
        gateway.UrlByFileId["own-a"] = "http://dl/a";
        var fetcher = new FakeBlockFetcher();
        var state = new PipelineState(dir.Path);
        state.Files["f1"] = new FileRecord("a.mp4", 262144 * 2, "own-a", null);

        var pipeline = new FilePipeline(gateway, fetcher, state, dir.Path, OneLane());
        var results = await pipeline.RunAsync(new[] { F("f1", "a.mp4", 262144 * 2) }, CancellationToken.None);

        Assert.Equal(FileOutcome.Done, results[0].Outcome);
        // 只下载了缺失的那一块
        Assert.Single(fetcher.Calls);
        Assert.Contains(":262144-", fetcher.Calls[0]);
        Assert.Empty(gateway.Restored); // 复用了 state 里的 ownId，没有重新 restore
    }

    [Fact]
    public async Task Skips_files_renamed_by_title_pipeline()
    {
        using var dir = new TempDir();
        string outDir = System.IO.Path.Combine(dir.Path, "CategoryA");
        Directory.CreateDirectory(outDir);
        File.WriteAllBytes(System.IO.Path.Combine(outDir, "CategoryA Ep01 TitleA.mp4"), new byte[262144 * 2]);
        File.WriteAllText(System.IO.Path.Combine(dir.Path, "rename-log.json"), """
        {"entries":[
          {"old":"CategoryA/clip_a.mp4","new":"CategoryA/CategoryA Ep01 TitleA.mp4"}
        ]}
        """);
        var map = RenameMap.Load(System.IO.Path.Combine(dir.Path, "rename-log.json"));
        var gateway = new FakePikPakGateway();
        var fetcher = new FakeBlockFetcher();
        var state = new PipelineState(dir.Path);

        var pipeline = new FilePipeline(gateway, fetcher, state, outDir, OneLane(), renameMap: map);
        var results = await pipeline.RunAsync(new[] { F("f1", "clip_a.mp4", 262144 * 2) }, CancellationToken.None);

        Assert.Equal(FileOutcome.Skipped, results[0].Outcome);
        Assert.Empty(gateway.Restored);
        Assert.Empty(fetcher.Calls);
    }

    [Fact]
    public async Task Deletes_leftover_own_id_when_file_already_complete()
    {
        using var dir = new TempDir();
        File.WriteAllBytes(System.IO.Path.Combine(dir.Path, "a.mp4"), new byte[262144 * 2]);
        var gateway = new FakePikPakGateway();
        var state = new PipelineState(dir.Path);
        state.Files["f1"] = new FileRecord("a.mp4", 262144 * 2, "own-old", null);

        var pipeline = new FilePipeline(gateway, new FakeBlockFetcher(), state, dir.Path, OneLane());
        await pipeline.RunAsync(new[] { F("f1", "a.mp4", 262144 * 2) }, CancellationToken.None);

        Assert.Contains("own-old", gateway.Deleted);
    }

    [Fact]
    public async Task Complete_file_with_leftover_full_dlstate_is_skipped_and_dlstate_cleaned()
    {
        // 旧竞态：下载完成后 .dlstate.json 被保存循环写回且块全满；不能因此重跑 restore
        using var dir = new TempDir();
        var path = System.IO.Path.Combine(dir.Path, "a.mp4");
        File.WriteAllBytes(path, new byte[262144 * 2]);
        var ds = DownloadState.Create(262144 * 2, 4);
        for (int i = 0; i < ds.BlockCount; i++) ds.MarkDone(i);
        ds.Save(path + ".dlstate.json");
        var gateway = new FakePikPakGateway { NextOwnId = "own-a" };
        gateway.UrlByFileId["own-a"] = "http://dl/a";
        var fetcher = new FakeBlockFetcher();
        var state = new PipelineState(dir.Path);

        var pipeline = new FilePipeline(gateway, fetcher, state, dir.Path, OneLane());
        var results = await pipeline.RunAsync(new[] { F("f1", "a.mp4", 262144 * 2) }, CancellationToken.None);

        Assert.Equal(FileOutcome.Skipped, results[0].Outcome);
        Assert.Empty(gateway.Restored);
        Assert.Empty(fetcher.Calls);
        Assert.False(File.Exists(path + ".dlstate.json"));
    }

    [Fact]
    public async Task Done_file_has_no_leftover_dlstate_after_completion()
    {
        using var dir = new TempDir();
        var gateway = new FakePikPakGateway { NextOwnId = "own-a" };
        gateway.UrlByFileId["own-a"] = "http://dl/a";
        var state = new PipelineState(dir.Path);
        var pipeline = new FilePipeline(gateway, new FakeBlockFetcher(), state, dir.Path, OneLane());

        var results = await pipeline.RunAsync(new[] { F("f1", "a.mp4", 262144 * 2) }, CancellationToken.None);

        Assert.Equal(FileOutcome.Done, results[0].Outcome);
        Assert.False(File.Exists(System.IO.Path.Combine(dir.Path, "a.mp4.dlstate.json")));
    }

    [Fact]
    public async Task Skips_duplicate_when_primary_done_and_cleans_partial()
    {
        using var dir = new TempDir();
        string dupPath = System.IO.Path.Combine(dir.Path, "dup.mp4");
        File.WriteAllBytes(dupPath, new byte[1000]);
        File.WriteAllText(dupPath + ".dlstate.json", "{}");
        var gateway = new FakePikPakGateway { NextOwnId = "own-dup" };
        gateway.UrlByFileId["own-dup"] = "http://dl/dup";
        var fetcher = new FakeBlockFetcher();
        var state = new PipelineState(dir.Path);
        state.Files["primary"] = new FileRecord("primary.mp4", 262144 * 2, null, "done");
        state.Files["dup"] = new FileRecord("dup.mp4", 262144 * 2, "own-dup", null);
        File.WriteAllText(System.IO.Path.Combine(dir.Path, "duplicates.json"), """
        {"groups":[{"primary":"primary","duplicates":["dup"]}]}
        """);
        var map = DuplicateMap.Load(System.IO.Path.Combine(dir.Path, "duplicates.json"));

        var pipeline = new FilePipeline(gateway, fetcher, state, dir.Path, OneLane(), duplicates: map);
        var results = await pipeline.RunAsync(new[] { F("dup", "dup.mp4", 262144 * 2) }, CancellationToken.None);

        Assert.Equal(FileOutcome.Skipped, results[0].Outcome);
        Assert.Empty(gateway.Restored);
        Assert.Empty(fetcher.Calls);
        Assert.Contains("own-dup", gateway.Deleted);
        Assert.False(File.Exists(dupPath));
        Assert.False(File.Exists(dupPath + ".dlstate.json"));
        Assert.Equal("done", state.Files["dup"].Status);
    }

    [Fact]
    public async Task Downloads_duplicate_when_primary_not_done_yet()
    {
        using var dir = new TempDir();
        var gateway = new FakePikPakGateway { NextOwnId = "own-dup" };
        gateway.UrlByFileId["own-dup"] = "http://dl/dup";
        var fetcher = new FakeBlockFetcher();
        var state = new PipelineState(dir.Path);
        state.Files["primary"] = new FileRecord("primary.mp4", 262144 * 2, null, null);
        File.WriteAllText(System.IO.Path.Combine(dir.Path, "duplicates.json"), """
        {"groups":[{"primary":"primary","duplicates":["dup"]}]}
        """);
        var map = DuplicateMap.Load(System.IO.Path.Combine(dir.Path, "duplicates.json"));

        var pipeline = new FilePipeline(gateway, fetcher, state, dir.Path, OneLane(), duplicates: map);
        var results = await pipeline.RunAsync(new[] { F("dup", "dup.mp4", 262144 * 2) }, CancellationToken.None);

        Assert.Equal(FileOutcome.Done, results[0].Outcome);
        Assert.Equal(new[] { "dup" }, gateway.Restored.ToArray());
    }

    [Fact]
    public async Task Re_restores_when_ownid_not_found_on_current_account()
    {
        // 换号后旧 ownId 在新账号里不存在（error 5 file_not_found）：不能每轮都失败，要清掉并重新 restore
        using var dir = new TempDir();
        var gateway = new FakePikPakGateway { NextOwnId = "own-new" };
        gateway.UrlByFileId["own-new"] = "http://dl/a";
        gateway.OnGetOwnFile = id => id == "own-old"
            ? new PikPakApiException(5, "error 5: File or folder is not found file_not_found")
            : null;
        var fetcher = new FakeBlockFetcher();
        var state = new PipelineState(dir.Path);
        state.Files["f1"] = new FileRecord("a.mp4", 262144 * 2, "own-old", null);

        var pipeline = new FilePipeline(gateway, fetcher, state, dir.Path, OneLane());
        var results = await pipeline.RunAsync(new[] { F("f1", "a.mp4", 262144 * 2) }, CancellationToken.None);

        Assert.Equal(FileOutcome.Done, results[0].Outcome);
        Assert.Equal(new[] { "f1" }, gateway.Restored.ToArray());
        Assert.NotEmpty(fetcher.Calls);
    }

    [Fact]
    public void Pipeline_state_roundtrips_and_reads_pascal_case()
    {
        using var dir = new TempDir();
        var s1 = new PipelineState(dir.Path);
        s1.Files["f1"] = new FileRecord("a.mp4", 123, "own-1", "done");
        s1.Save();

        var s2 = new PipelineState(dir.Path);
        Assert.Equal("a.mp4", s2.Files["f1"].Name);
        Assert.Equal(123, s2.Files["f1"].Size);
        Assert.Equal("own-1", s2.Files["f1"].OwnId);
        Assert.Equal("done", s2.Files["f1"].Status);

        // Legacy PascalCase state file can still be loaded cleanly.
        string legacyPascal = """{"files":{"f2":{"Name":"b.mp4","Size":456,"OwnId":"own-2","Status":"done"}}}""";
        File.WriteAllText(System.IO.Path.Combine(dir.Path, "nwzl_state.json"), legacyPascal);
        var s3 = new PipelineState(dir.Path);
        Assert.Equal("b.mp4", s3.Files["f2"].Name);
        Assert.Equal(456, s3.Files["f2"].Size);
        Assert.Equal("own-2", s3.Files["f2"].OwnId);
        Assert.Equal("done", s3.Files["f2"].Status);
    }

    [Fact]
    public async Task Auth_expired_4126_breaks_queue_immediately_without_touching_next_file()
    {
        using var dir = new TempDir();
        var seenOwnIds = new List<string>();
        var gateway = new FakePikPakGateway
        {
            OnGetOwnFile = id =>
            {
                seenOwnIds.Add(id);
                return new PikPakAuthExpiredException(4126, "error 4126: invalid refresh token invalid_grant", "invalid_grant");
            },
        };
        var state = new PipelineState(dir.Path);
        state.Files["f1"] = new FileRecord("a.mp4", 262144 * 2, "own-1", null);
        state.Files["f2"] = new FileRecord("b.mp4", 262144 * 2, "own-2", null);

        var pipeline = new FilePipeline(gateway, new FakeBlockFetcher(), state, dir.Path, OneLane());
        var results = await pipeline.RunAsync(
            new[] { F("f1", "a.mp4", 262144 * 2), F("f2", "b.mp4", 262144 * 2) },
            CancellationToken.None);

        Assert.Single(results);
        Assert.Equal(FileOutcome.AuthExpired, results[0].Outcome);
        Assert.Equal(4126, results[0].ErrorCode);
        Assert.Equal(new[] { "own-1" }, seenOwnIds);
        Assert.Empty(gateway.Restored);
    }

    [Fact]
    public async Task Auth_expired_invalid_grant_breaks_queue_immediately()
    {
        using var dir = new TempDir();
        var gateway = new FakePikPakGateway
        {
            OnGetOwnFile = _ => new PikPakApiException(0, "error 0: invalid_grant"),
        };
        var state = new PipelineState(dir.Path);
        state.Files["f1"] = new FileRecord("a.mp4", 262144 * 2, "own-1", null);
        state.Files["f2"] = new FileRecord("b.mp4", 262144 * 2, "own-2", null);

        var pipeline = new FilePipeline(gateway, new FakeBlockFetcher(), state, dir.Path, OneLane());
        var results = await pipeline.RunAsync(
            new[] { F("f1", "a.mp4", 262144 * 2), F("f2", "b.mp4", 262144 * 2) },
            CancellationToken.None);

        Assert.Single(results);
        Assert.Equal(FileOutcome.AuthExpired, results[0].Outcome);
    }

    [Fact]
    public async Task Error_5_on_cached_ownid_clears_ownid_and_retries_restore_once()
    {
        using var dir = new TempDir();
        var gateway = new FakePikPakGateway { NextOwnId = "own-new" };
        gateway.UrlByFileId["own-new"] = "http://dl/a";
        gateway.OnGetOwnFile = id => id == "own-old"
            ? new PikPakFileNotFoundException(5, "error 5: file_not_found", "file_not_found")
            : null;
        var state = new PipelineState(dir.Path);
        state.Files["f1"] = new FileRecord("a.mp4", 262144 * 2, "own-old", null);

        var pipeline = new FilePipeline(gateway, new FakeBlockFetcher(), state, dir.Path, OneLane());
        var results = await pipeline.RunAsync(new[] { F("f1", "a.mp4", 262144 * 2) }, CancellationToken.None);

        Assert.Equal(FileOutcome.Done, results[0].Outcome);
        Assert.Equal(new[] { "f1" }, gateway.Restored);
        Assert.Null(state.Files["f1"].OwnId);
        Assert.DoesNotContain("own-old", gateway.Deleted);
    }

    [Fact]
    public async Task Error_5_twice_fails_with_error_code_5()
    {
        using var dir = new TempDir();
        var gateway = new FakePikPakGateway
        {
            NextOwnId = "own-new",
            OnGetOwnFile = _ => new PikPakFileNotFoundException(5, "error 5: file_not_found", "file_not_found"),
        };
        var state = new PipelineState(dir.Path);
        state.Files["f1"] = new FileRecord("a.mp4", 262144 * 2, "own-old", null);

        var pipeline = new FilePipeline(gateway, new FakeBlockFetcher(), state, dir.Path, OneLane());
        var results = await pipeline.RunAsync(new[] { F("f1", "a.mp4", 262144 * 2) }, CancellationToken.None);

        Assert.Equal(FileOutcome.Failed, results[0].Outcome);
        Assert.Equal(5, results[0].ErrorCode);
        Assert.Single(gateway.Restored);
    }
}

public class SupervisorTests
{
    private static Nwzl.Core.Config.NwzlConfig MakeConfig(string dir)
    {
        string cfgPath = Path.Combine(dir, "nwzl.json");
        File.WriteAllText(cfgPath, """
        {
          "shareId": "DEMO_SHARE_ID",
          "outDir": "downloads",
          "linksFile": "links.json",
          "stateFile": "nwzl_state.json",
          "eventsFile": "nwzl_events.jsonl",
          "statusFile": "status.json",
          "lanes": [
            { "name": "direct", "kind": "direct", "proxy": "", "conns": 2, "enabled": true },
            { "name": "disabled-u", "kind": "usque", "proxy": "http://127.0.0.1:18999", "conns": 2, "enabled": false }
          ]
        }
        """);
        File.WriteAllText(Path.Combine(dir, "links.json"), """
        {
          "shareId": "DEMO_SHARE_ID",
          "files": [
            { "id": "f1", "name": "clip_1.mp4", "size": 262144, "ancestors": ["anc"] }
          ]
        }
        """);
        return Nwzl.Core.Config.NwzlConfig.Load(cfgPath);
    }

    private static void WriteAccount(string accountsDir, string uid, string refreshToken)
    {
        Directory.CreateDirectory(accountsDir);
        File.WriteAllText(Path.Combine(accountsDir, $"state.{uid}.json"),
            $$"""{"user_id":"{{uid}}","device_id":"dev1","refresh_token":"{{refreshToken}}","access_token":"","expires_at":0}""");
    }

    [Fact]
    public async Task Supervisor_stops_on_stop_flag_and_writes_atomic_status_and_masked_account()
    {
        using var dir = new TempDir();
        string accountsDir = Path.Combine(dir.Path, "accounts");
        WriteAccount(accountsDir, "user_secret_123456", "rt_super_secret_token");
        var cfg = MakeConfig(dir.Path);
        File.WriteAllText(cfg.ResolveStopFlagFile(), "stop");

        var monitor = new Nwzl.Core.Monitor.DownloadMonitor();
        monitor.AttachEventLog(new Nwzl.Core.Monitor.EventLog(cfg.ResolveEventsFile()));

        var sup = new Supervisor(
            cfg,
            monitor,
            accountsDir,
            _ => throw new InvalidOperationException("should not login when stop.flag exists"),
            () => new LaneRegistry(),
            new FakeBlockFetcher(),
            chromeSync: _ => Array.Empty<string>());

        int exit = await sup.RunAsync(CancellationToken.None);

        Assert.Equal(Nwzl.Core.Common.ExitCodes.Ok, exit);
        Assert.Equal(SupervisorOutcome.Stopped, sup.LastOutcome);
        Assert.False(File.Exists(cfg.ResolveStopFlagFile()));
        Assert.True(File.Exists(cfg.ResolveStatusFile()));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));

        var snap = StatusFile.ReadSnapshot(cfg.ResolveStatusFile());
        Assert.NotNull(snap);
        Assert.Equal("stopped", snap!.State);
        Assert.Contains(snap.RecentEvents, e => e.Event == "supervisor_stop");
    }

    [Fact]
    public async Task Supervisor_exits_auth_expired_and_logs_error_without_leaking_tokens_or_full_uid()
    {
        using var dir = new TempDir();
        string accountsDir = Path.Combine(dir.Path, "accounts");
        const string rawUid = "user_secret_987654";
        const string rawToken = "rt_must_never_leak_999";
        WriteAccount(accountsDir, rawUid, rawToken);
        var cfg = MakeConfig(dir.Path);

        var monitor = new Nwzl.Core.Monitor.DownloadMonitor();
        monitor.AttachEventLog(new Nwzl.Core.Monitor.EventLog(cfg.ResolveEventsFile()));

        var sup = new Supervisor(
            cfg,
            monitor,
            accountsDir,
            acct =>
            {
                var h = new FakeHttpHandler();
                h.Enqueue(400, """{"error_code":4126,"error":"invalid_grant","error_description":"invalid refresh token"}""");
                return new PikPakClient(new HttpClient(h), new PikPakClientOptions
                {
                    DeviceId = acct.DeviceId,
                    RefreshToken = acct.RefreshToken,
                });
            },
            () => new LaneRegistry(),
            new FakeBlockFetcher(),
            chromeSync: _ => Array.Empty<string>());

        int exit = await sup.RunAsync(CancellationToken.None);

        Assert.Equal(Nwzl.Core.Common.ExitCodes.AuthExpired, exit);
        Assert.Equal(SupervisorOutcome.AuthExpired, sup.LastOutcome);

        var snap = StatusFile.ReadSnapshot(cfg.ResolveStatusFile())!;
        Assert.Equal("waiting_login", snap.State);
        Assert.Equal("user***", snap.AccountMasked);
        Assert.Equal(4126, snap.LastErrorCode);

        string statusText = File.ReadAllText(cfg.ResolveStatusFile());
        string eventsText = File.ReadAllText(cfg.ResolveEventsFile());
        Assert.DoesNotContain(rawUid, statusText);
        Assert.DoesNotContain(rawToken, statusText);
        Assert.DoesNotContain(rawUid, eventsText);
        Assert.DoesNotContain(rawToken, eventsText);

        var events = StatusFile.ReadEvents(cfg.ResolveEventsFile(), 50);
        Assert.Contains(events, e => e.Level == "ERROR" && e.ErrorCode == 4126 && e.Event == "auth_expired");
        Assert.Contains(events, e => e.Event == "supervisor_stop");
    }

    [Fact]
    public async Task Supervisor_logs_blocks_failed_as_error_and_stops_via_flag()
    {
        using var dir = new TempDir();
        string accountsDir = Path.Combine(dir.Path, "accounts");
        WriteAccount(accountsDir, "acct_alpha_1111", "rt_alpha");
        var cfg = MakeConfig(dir.Path);

        var monitor = new Nwzl.Core.Monitor.DownloadMonitor();
        monitor.AttachEventLog(new Nwzl.Core.Monitor.EventLog(cfg.ResolveEventsFile()));

        var fetcher = new FakeBlockFetcher
        {
            BeforeFetch = (_, _, _) => throw new FetchException(FetchErrorKind.Transient, "network down"),
        };

        var sup = new Supervisor(
            cfg,
            monitor,
            accountsDir,
            acct =>
            {
                var handler = new FakeHttpHandler();
                handler.Enqueue(200, """{"captcha_token":"CAP1"}""");
                handler.Enqueue(200, """{"quota":{"limit":"1000","usage":"200"}}""");
                handler.Enqueue(200, """{"files":[]}""");
                handler.Enqueue(200, """{"restore_status":"RESTORE_COMPLETE","params":{"trace_file_ids":"{\"f1\":\"own1\"}"}}""");
                handler.Enqueue(200, """{"id":"own1","name":"clip_1.mp4","size":"262144","web_content_link":"http://dl/1"}""");
                return new PikPakClient(new HttpClient(handler), new PikPakClientOptions
                {
                    DeviceId = acct.DeviceId,
                    RefreshToken = acct.RefreshToken,
                    AccessToken = "CACHED_AT",
                    ExpiresAtMs = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(),
                });
            },
            () =>
            {
                var reg = new LaneRegistry();
                foreach (var l in cfg.Lanes) reg.Add(l);
                return reg;
            },
            fetcher,
            chromeSync: _ => Array.Empty<string>(),
            maxAttemptsPerBlock: 2);

        using var cts = new CancellationTokenSource();
        var runTask = sup.RunAsync(cts.Token);
        // Wait for the failure event, then request graceful shutdown via stop.flag.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && !runTask.IsCompleted)
        {
            if (StatusFile.ReadEvents(cfg.ResolveEventsFile(), 50).Any(e => e.Event == "blocks_exhausted"))
            {
                File.WriteAllText(cfg.ResolveStopFlagFile(), "stop");
                break;
            }
            await Task.Delay(50);
        }
        int exit = await runTask;

        Assert.Equal(Nwzl.Core.Common.ExitCodes.Ok, exit);
        var events = StatusFile.ReadEvents(cfg.ResolveEventsFile(), 50);
        Assert.Contains(events, e => e.Level == "ERROR" && e.Event == "blocks_exhausted");
        Assert.DoesNotContain(events, e => e.Level == "INFO" && e.Message.Contains("blocks failed after retries"));

        var snap = StatusFile.ReadSnapshot(cfg.ResolveStatusFile())!;
        Assert.Equal(1, snap.FilesFailed);
        Assert.Equal(1000, snap.QuotaLimitBytes);
        Assert.Equal(200, snap.QuotaUsedBytes);
        Assert.DoesNotContain(snap.Lanes, l => l.Name == "disabled-u");
    }
}

public sealed class TempDir : IDisposable
{
    public string Path { get; }
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nwzl-t-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }
    public void Dispose() => Directory.Delete(Path, true);
}
