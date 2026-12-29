using System.Net;
using System.Text;
using System.Text.Json;
using Nwzl.Core.Config;
using Nwzl.Core.Media;

namespace Nwzl.Core.Tests;

public sealed class MediaPipelineTests : IDisposable
{
    private readonly string _root;

    public MediaPipelineTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nwzl-media-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private string SubPath(params string[] parts) => Path.Combine(new[] { _root }.Concat(parts).ToArray());

    private static string WriteFileBytes(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    // -------------------------------------------------------------------------
    // ContentFingerprint tests
    // -------------------------------------------------------------------------

    [Fact]
    public void ContentFingerprint_IsStableAcrossRenameMoveAndMtime_WithoutFilenameSalting()
    {
        byte[] data = Encoding.UTF8.GetBytes("documentary-stream-payload-0123456789");
        string original = WriteFileBytes(SubPath("folderA", "lecture.mp4"), data);
        string dupNamed = WriteFileBytes(SubPath("folderA", "lecture（重复）.mp4"), data);
        string moved = WriteFileBytes(SubPath("folderB", "renamed_copy.mp4"), data);
        File.SetLastWriteTimeUtc(moved, new DateTime(2021, 5, 1, 12, 0, 0, DateTimeKind.Utc));

        var k1 = ContentFingerprint.ComputeContentKey(original);
        var k2 = ContentFingerprint.ComputeContentKey(dupNamed);
        var k3 = ContentFingerprint.ComputeContentKey(moved);

        Assert.Equal(ContentFingerprint.KeyHexLength, k1.Key.Length);
        Assert.Equal(k1.Key, k2.Key);
        Assert.Equal(k1.Key, k3.Key);
        Assert.Equal(data.LongLength, k1.Size);
        Assert.NotEqual(k1.MtimeUnix, k3.MtimeUnix);
    }

    [Fact]
    public async Task ContentFingerprint_HandlesEmptyAndLargeSampledFilesAndFullSha256Match()
    {
        string emptyA = WriteFileBytes(SubPath("e1.mp4"), Array.Empty<byte>());
        string emptyB = WriteFileBytes(SubPath("e2.mp4"), Array.Empty<byte>());
        Assert.Equal(ContentFingerprint.ComputeContentKey(emptyA).Key, ContentFingerprint.ComputeContentKey(emptyB).Key);
        Assert.True(await ContentFingerprint.ContentMatchAsync(emptyA, emptyB));

        // 2.5 MiB files differing only in the middle (outside head 1 MiB + tail 1 MiB sample window).
        int totalLen = (2 * 1024 * 1024) + (512 * 1024);
        byte[] bufA = new byte[totalLen];
        byte[] bufB = new byte[totalLen];
        Random.Shared.NextBytes(bufA);
        Array.Copy(bufA, bufB, bufA.Length);
        bufB[totalLen / 2] ^= 0xFF;

        string largeA = WriteFileBytes(SubPath("largeA.mp4"), bufA);
        string largeB = WriteFileBytes(SubPath("largeB.mp4"), bufB);

        // Head + tail sample key matches, but full SHA-256 verification catches the middle-byte difference.
        Assert.Equal(ContentFingerprint.ComputeContentKey(largeA).Key, ContentFingerprint.ComputeContentKey(largeB).Key);
        Assert.False(await ContentFingerprint.ContentMatchAsync(largeA, largeB));
        Assert.NotEqual(
            await ContentFingerprint.ComputeFullSha256Async(largeA),
            await ContentFingerprint.ComputeFullSha256Async(largeB));
    }

    [Fact]
    public void ContentFingerprint_AssignManifestIds_ProducesZeroCollisionsDeterministically()
    {
        var items = new[]
        {
            (@"SeriesB\copy2.mp4", "aabbccddeeff"),
            ("SeriesA/primary.mp4", "aabbccddeeff"),
            ("SeriesC/copy3.mp4", "aabbccddeeff"),
            ("SeriesA/other.mp4", "112233445566"),
        };

        var assigned = ContentFingerprint.AssignManifestIds(items);

        Assert.Equal(4, assigned.Count);
        Assert.Equal(4, assigned.Select(a => a.Id).Distinct(StringComparer.Ordinal).Count());

        var primary = assigned.Single(a => a.RelativePath == "SeriesA/primary.mp4");
        Assert.Equal("aabbccddeeff", primary.Id);
        Assert.False(primary.IsDuplicate);

        var copy2 = assigned.Single(a => a.RelativePath == "SeriesB/copy2.mp4");
        Assert.True(copy2.IsDuplicate);
        Assert.NotEqual(primary.Id, copy2.Id);
        Assert.Equal(ContentFingerprint.KeyHexLength, copy2.Id.Length);

        // Deterministic across input order.
        var reversed = ContentFingerprint.AssignManifestIds(items.Reverse());
        Assert.Equal(assigned, reversed);
    }

    // -------------------------------------------------------------------------
    // ArchiveBuilder tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ArchiveBuilder_MarksStatusesFollowsRenameChainCachesProbeAndEscapesCsv()
    {
        string lib = SubPath("lib");
        string stateDir = SubPath("state", "titles");
        Directory.CreateDirectory(stateDir);

        byte[] content1 = Encoding.UTF8.GetBytes("archive-video-primary-content-001");
        string renamedPath = WriteFileBytes(SubPath("lib", "Documentaries", "Coastal Harbor, Morning.mp4"), content1);
        string key1 = ContentFingerprint.ComputeContentKey(renamedPath).Key;

        string linksFile = SubPath("links.json");
        File.WriteAllText(linksFile, JsonSerializer.Serialize(new
        {
            shareId = "share-demo-01",
            files = new object[]
            {
                new { id = "id-primary", name = "raw_001.mp4", size = content1.Length },
                new { id = "id-dup-obj", name = "raw_001_copy.mp4", size = content1.Length },
                new { id = "id-dup-str", name = "raw_001_copy2.mp4", size = content1.Length },
                new { id = "id-missing", name = "raw_missing.mp4", size = 999999L },
            },
        }));

        string dupFile = SubPath("duplicates.json");
        File.WriteAllText(dupFile, JsonSerializer.Serialize(new
        {
            groups = new object[]
            {
                new
                {
                    primary = new { id = "id-primary" },
                    duplicates = new object[]
                    {
                        new { id = "id-dup-obj" },
                        "id-dup-str",
                    },
                },
            },
        }));

        string renameLog = SubPath("state", "rename-log.json");
        File.WriteAllText(renameLog, JsonSerializer.Serialize(new
        {
            entries = new object[]
            {
                new { old = "Documentaries/raw_001.mp4", @new = "Documentaries/mid_001.mp4", contentKey = key1 },
                new { old = "Documentaries/mid_001.mp4", @new = "Documentaries/Coastal Harbor, Morning.mp4", contentKey = key1 },
            },
        }));

        File.WriteAllText(Path.Combine(stateDir, $"{key1}.json"), JsonSerializer.Serialize(new
        {
            contentKey = key1,
            status = "ok",
            title = "Coastal Harbor, \"Morning\"",
            summary = "Tide study, part 1",
        }));

        string shareTimes = SubPath("share_times.json");
        File.WriteAllText(shareTimes, JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["id-primary"] = "2026-01-10T08:00:00Z",
        }));

        string archiveJson = SubPath("archive.json");
        string archiveCsv = SubPath("archive.csv");
        int probeCalls = 0;

        var opts = new ArchiveBuildOptions
        {
            LinksFile = linksFile,
            DuplicatesFile = dupFile,
            ShareTimesFile = shareTimes,
            LibraryRoot = lib,
            StateDir = stateDir,
            RenameLogFile = renameLog,
            ArchiveFile = archiveJson,
            ArchiveCsvFile = archiveCsv,
            UseFfprobe = false,
            CreationTimeProber = (_, _) =>
            {
                probeCalls++;
                return Task.FromResult<string?>("2025-12-20T10:30:00Z");
            },
        };

        var res1 = await ArchiveBuilder.BuildAsync(opts);
        Assert.Equal("share-demo-01", res1.ShareId);
        Assert.Equal(4, res1.Total);
        Assert.Equal(1, res1.Downloaded);
        Assert.Equal(2, res1.SkippedDuplicate);
        Assert.Equal(1, res1.Missing);
        Assert.Equal(1, probeCalls);

        var primaryEntry = res1.Entries.Single(e => e.Id == "id-primary");
        Assert.Equal("downloaded", primaryEntry.Status);
        Assert.Equal(key1, primaryEntry.ContentKey);
        Assert.Equal("Coastal Harbor, \"Morning\"", primaryEntry.Title);
        Assert.Equal("2026-01-10T08:00:00Z", primaryEntry.ShareCreatedAt);
        Assert.Equal("2025-12-20T10:30:00Z", primaryEntry.MediaCreatedAt);

        Assert.All(
            res1.Entries.Where(e => e.Id.StartsWith("id-dup", StringComparison.Ordinal)),
            e =>
            {
                Assert.Equal("skipped_duplicate", e.Status);
                Assert.Equal("id-primary", e.DuplicateOf);
            });
        Assert.Equal("missing", res1.Entries.Single(e => e.Id == "id-missing").Status);

        // Second run must reuse cached mediaCreatedAt without re-probing.
        var res2 = await ArchiveBuilder.BuildAsync(opts);
        Assert.Equal(1, probeCalls);
        Assert.Equal("2025-12-20T10:30:00Z", res2.Entries.Single(e => e.Id == "id-primary").MediaCreatedAt);

        // Verify UTF-8 BOM and RFC-4180 escaping in CSV.
        byte[] csvBytes = File.ReadAllBytes(archiveCsv);
        Assert.True(csvBytes.Length > 3 && csvBytes[0] == 0xEF && csvBytes[1] == 0xBB && csvBytes[2] == 0xBF);
        string csvText = Encoding.UTF8.GetString(csvBytes, 3, csvBytes.Length - 3);
        Assert.Contains("\"Coastal Harbor, \"\"Morning\"\"\"", csvText);
        Assert.Contains("\"Tide study, part 1\"", csvText);
    }

    // -------------------------------------------------------------------------
    // TitlePipeline tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task TitlePipeline_IsolatesPerFileFailures_AndHandlesDuplicateSiblings()
    {
        string lib = SubPath("lib");
        string stateDir = SubPath("state", "titles");
        string renameLog = SubPath("state", "rename-log.json");
        string summariesFile = SubPath("data", "summaries.json");

        string badFile = WriteFileBytes(SubPath("lib", "Talks", "01_corrupt.mp4"), Encoding.UTF8.GetBytes("bad-video-bytes"));
        string goodFile1 = WriteFileBytes(SubPath("lib", "Talks", "02_good_a.mp4"), Encoding.UTF8.GetBytes("good-video-bytes-unique"));
        string goodFile2 = WriteFileBytes(SubPath("lib", "Talks", "03_good_b.mp4"), Encoding.UTF8.GetBytes("good-video-bytes-unique"));
        string goodKey = ContentFingerprint.ComputeContentKey(goodFile1).Key;

        var handler = new FakeHttpHandler();
        handler.Enqueue(200, JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new
                    {
                        content = "```json\n{\"title\":\"Consensus Algorithms Lecture\",\"summary\":\"Explains Paxos and Raft clearly.\",\"evidence\":[\"slide 1\",\"diagram\"]}\n```",
                    },
                },
            },
        }));

        var events = new List<TitleProgressEvent>();
        using var client = new HttpClient(handler);
        var res = await TitlePipeline.RunAsync(new TitlePipelineOptions
        {
            Config = new TitlePipelineConfig
            {
                BaseUrl = "https://api.example.test/v1",
                Model = "vision-test",
                ApiKey = "sk-super-secret-token-value",
                Concurrency = 1,
                MaxTitleLength = 40,
                MaxSummaryLength = 80,
            },
            LibraryRoot = lib,
            StateDir = stateDir,
            RenameLogFile = renameLog,
            SummariesFile = summariesFile,
            HttpClient = client,
            OnProgress = e => events.Add(e),
            ContactSheetBuilder = (video, _, _) =>
            {
                if (video.FileName.Contains("corrupt", StringComparison.Ordinal))
                    throw new InvalidOperationException("ffprobe failed on corrupt stream");
                return Task.FromResult<IReadOnlyList<byte[]>>(new[] { new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 } });
            },
        });

        Assert.Equal(3, res.Scanned);
        Assert.Equal(2, res.Todo); // corrupt + 1 unique content key for the 2 identical good files
        Assert.Equal(1, res.Succeeded);
        Assert.Equal(1, res.Failed);
        Assert.Equal(2, res.Renamed);
        Assert.False(res.AuthFailed);
        Assert.Single(handler.Requests); // identical content called LLM only once

        Assert.True(File.Exists(badFile));
        Assert.True(File.Exists(SubPath("lib", "Talks", "Consensus Algorithms Lecture.mp4")));
        Assert.True(File.Exists(SubPath("lib", "Talks", "Consensus Algorithms Lecture (dup).mp4")));
        Assert.False(File.Exists(goodFile1));
        Assert.False(File.Exists(goodFile2));

        // Ensure JSONL progress never leaks API key.
        Assert.All(events, e => Assert.DoesNotContain("sk-super-secret-token-value", e.ToJsonLine(), StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(stateDir, $"{goodKey}.json")));
        Assert.True(File.Exists(summariesFile));
        Assert.True(File.Exists(renameLog));
    }

    [Fact]
    public async Task TitlePipeline_ApplyOnly_RenamesFromCacheByContentKeyWithoutCallingLlm()
    {
        string lib = SubPath("lib");
        string stateDir = SubPath("state", "titles");
        Directory.CreateDirectory(stateDir);

        string filePath = WriteFileBytes(SubPath("lib", "Archive", "2026-04-12_clip.mp4"), Encoding.UTF8.GetBytes("cached-video-bytes"));
        string key = ContentFingerprint.ComputeContentKey(filePath).Key;

        File.WriteAllText(Path.Combine(stateDir, $"{key}.json"), JsonSerializer.Serialize(new
        {
            contentKey = key,
            status = "ok",
            title = "Harbor Fog Timelapse",
            summary = "Short archival clip.",
            promptVersion = 1,
        }));

        var handler = new FakeHttpHandler();
        using var client = new HttpClient(handler);
        bool sheetCalled = false;

        var res = await TitlePipeline.RunAsync(new TitlePipelineOptions
        {
            Config = new TitlePipelineConfig { BaseUrl = "https://api.example.test", Model = "m" },
            LibraryRoot = lib,
            StateDir = stateDir,
            RenameLogFile = SubPath("state", "rename-log.json"),
            SummariesFile = SubPath("data", "summaries.json"),
            ApplyOnly = true,
            HttpClient = client,
            ContactSheetBuilder = (_, _, _) =>
            {
                sheetCalled = true;
                throw new InvalidOperationException("Should not run in ApplyOnly mode.");
            },
        });

        Assert.False(sheetCalled);
        Assert.Empty(handler.Requests);
        Assert.Equal(1, res.Cached);
        Assert.Equal(0, res.Todo);
        Assert.Equal(1, res.Renamed);
        Assert.True(File.Exists(SubPath("lib", "Archive", "Harbor Fog Timelapse.mp4")));
    }

    [Fact]
    public async Task TitlePipeline_Http401_AbortsBatchWithoutRetryOrCachePoisoning()
    {
        string lib = SubPath("lib");
        string stateDir = SubPath("state", "titles");
        string f1 = WriteFileBytes(SubPath("lib", "Talks", "01.mp4"), Encoding.UTF8.GetBytes("vid-1"));
        WriteFileBytes(SubPath("lib", "Talks", "02.mp4"), Encoding.UTF8.GetBytes("vid-2"));
        string key1 = ContentFingerprint.ComputeContentKey(f1).Key;

        var handler = new FakeHttpHandler();
        handler.Enqueue(401, "{\"error\":\"invalid_api_key\"}");
        handler.Enqueue(200, "{}");

        using var client = new HttpClient(handler);
        var res = await TitlePipeline.RunAsync(new TitlePipelineOptions
        {
            Config = new TitlePipelineConfig
            {
                BaseUrl = "https://api.example.test/v1",
                Model = "vision-test",
                ApiKey = "bad-secret-key",
                Concurrency = 1,
            },
            LibraryRoot = lib,
            StateDir = stateDir,
            RenameLogFile = SubPath("state", "rename-log.json"),
            SummariesFile = SubPath("data", "summaries.json"),
            HttpClient = client,
            DelayAsync = (_, _) => Task.CompletedTask,
            ContactSheetBuilder = (_, _, _) => Task.FromResult<IReadOnlyList<byte[]>>(new[] { new byte[] { 1, 2, 3 } }),
        });

        Assert.True(res.AuthFailed);
        Assert.Single(handler.Requests); // zero retries and second file never called
        Assert.False(File.Exists(Path.Combine(stateDir, $"{key1}.json"))); // cache not poisoned
        Assert.All(res.Errors, err => Assert.DoesNotContain("bad-secret-key", err, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TitlePipeline_Http429_RetriesWithBackoffAndRespectsRetryAfter()
    {
        string lib = SubPath("lib");
        WriteFileBytes(SubPath("lib", "Talks", "01.mp4"), Encoding.UTF8.GetBytes("retry-vid"));

        var delays = new List<TimeSpan>();
        var handler = new FakeHttpHandler();
        handler.Enqueue(_ =>
        {
            var r = new HttpResponseMessage((HttpStatusCode)429)
            {
                Content = new StringContent("{\"error\":\"rate_limited\"}", Encoding.UTF8, "application/json"),
            };
            r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(5));
            return r;
        });
        handler.Enqueue(200, JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new
                    {
                        content = "{\"title\":\"Recovered Title\",\"summary\":\"Succeeded after backoff.\",\"evidence\":[]}",
                    },
                },
            },
        }));

        using var client = new HttpClient(handler);
        var res = await TitlePipeline.RunAsync(new TitlePipelineOptions
        {
            Config = new TitlePipelineConfig
            {
                BaseUrl = "https://api.example.test/v1",
                Model = "vision-test",
                ApiKey = "key",
            },
            LibraryRoot = lib,
            StateDir = SubPath("state", "titles"),
            RenameLogFile = SubPath("state", "rename-log.json"),
            SummariesFile = SubPath("data", "summaries.json"),
            BaseRetryDelay = TimeSpan.FromMilliseconds(50),
            DelayAsync = (d, _) =>
            {
                delays.Add(d);
                return Task.CompletedTask;
            },
            HttpClient = client,
            ContactSheetBuilder = (_, _, _) => Task.FromResult<IReadOnlyList<byte[]>>(new[] { new byte[] { 1, 2, 3 } }),
        });

        Assert.Equal(2, handler.Requests.Count);
        Assert.Single(delays);
        Assert.Equal(TimeSpan.FromSeconds(5), delays[0]);
        Assert.Equal(1, res.Succeeded);
        Assert.Equal(1, res.Renamed);
    }

    [Fact]
    public async Task TitlePipeline_DryRun_DoesNotMutateFilesystem()
    {
        string lib = SubPath("lib");
        string stateDir = SubPath("state", "titles");
        string renameLog = SubPath("state", "rename-log.json");
        string summariesFile = SubPath("data", "summaries.json");
        string orig = WriteFileBytes(SubPath("lib", "Talks", "01.mp4"), Encoding.UTF8.GetBytes("dry-run-vid"));

        var handler = new FakeHttpHandler();
        handler.Enqueue(200, "{\"choices\":[{\"message\":{\"content\":\"{\\\"title\\\":\\\"Planned Title\\\",\\\"summary\\\":\\\"Dry run summary\\\",\\\"evidence\\\":[]}\"}}]}");

        using var client = new HttpClient(handler);
        var res = await TitlePipeline.RunAsync(new TitlePipelineOptions
        {
            Config = new TitlePipelineConfig { BaseUrl = "https://api.example.test/v1", Model = "m" },
            LibraryRoot = lib,
            StateDir = stateDir,
            RenameLogFile = renameLog,
            SummariesFile = summariesFile,
            DryRun = true,
            HttpClient = client,
            ContactSheetBuilder = (_, _, _) => Task.FromResult<IReadOnlyList<byte[]>>(new[] { new byte[] { 9, 8 } }),
        });

        Assert.True(File.Exists(orig));
        Assert.False(File.Exists(renameLog));
        Assert.False(File.Exists(summariesFile));
        Assert.False(Directory.Exists(stateDir));
        Assert.Single(res.DryRunItems);
        Assert.Equal("Talks/Planned Title.mp4", res.DryRunItems[0].ProposedRelativePath);
    }

    [Fact]
    public void TitlePipeline_ParseLlmJson_EnforcesLimitsAndEvidenceCap()
    {
        string raw = "```json\n" + JsonSerializer.Serialize(new
        {
            title = new string('A', 60),
            summary = new string('B', 120),
            evidence = new[] { "e1", "e2", "e3", "e4", "e5", "e6", "e7", "e8" },
        }) + "\n```";

        var parsed = TitlePipeline.ParseLlmJson(raw, maxTitleLength: 24, maxSummaryLength: 50);
        Assert.Equal(24, parsed.Title.Length);
        Assert.Equal(50, parsed.Summary.Length);
        Assert.Equal(6, parsed.Evidence.Count);

        Assert.Throws<InvalidDataException>(() => TitlePipeline.ParseLlmJson("{\"title\":\"   \",\"summary\":\"ok\"}"));
    }

    [Fact]
    public void TitlePipeline_DefaultsAreNeutralAndMotionScoresWeightLowerRegion()
    {
        string combined = string.Join(
            "\n",
            new[] { TitlePipeline.DefaultSystemPrompt, TitlePipeline.DefaultUserPromptTemplate }
                .Concat(TitlePipeline.DefaultExampleTitles)
                .Concat(TitlePipeline.DefaultNamingRules.Select(r => r.Name + " " + r.Pattern)));

        foreach (string forbidden in new[] { "C:\\Users", "/Users/", "/home/", "pikpak_share_dl", "重复", "localhost:" })
            Assert.DoesNotContain(forbidden, combined, StringComparison.OrdinalIgnoreCase);

        Assert.Equal("CON_", TitlePipeline.SanitizeFileNameStem("CON", 40));
        Assert.Equal("A B C", TitlePipeline.SanitizeFileNameStem("A:B/C", 40));

        // 2 frames of 10x10 grayscale: upper diff vs lower diff must score lower diff higher (2.5x).
        byte[] upperDiff = new byte[200];
        for (int row = 0; row < 6; row++)
            for (int col = 0; col < 10; col++)
                upperDiff[100 + row * 10 + col] = 100;

        byte[] lowerDiff = new byte[200];
        for (int row = 6; row < 10; row++)
            for (int col = 0; col < 10; col++)
                lowerDiff[100 + row * 10 + col] = 100;

        double upperScore = TitlePipeline.ComputeMotionScores(upperDiff, 10, 10)[1];
        double lowerScore = TitlePipeline.ComputeMotionScores(lowerDiff, 10, 10)[1];
        Assert.True(lowerScore > upperScore);
    }

    // -------------------------------------------------------------------------
    // ManifestBuilder tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ManifestBuilder_HandlesInt64SizesCodecsDuplicatesSummariesIncrementalAndPruning()
    {
        string lib = SubPath("lib");
        string dataDir = SubPath("lib", "data");
        string thumbsDir = Path.Combine(dataDir, "thumbs");
        string spritesDir = Path.Combine(dataDir, "sprites");
        Directory.CreateDirectory(thumbsDir);
        Directory.CreateDirectory(spritesDir);

        string h264Path = WriteFileBytes(SubPath("lib", "SeriesA", "01_talk.mp4"), Encoding.UTF8.GetBytes("same-content-bytes"));
        string dupPath = WriteFileBytes(SubPath("lib", "SeriesB", "01_copy.mp4"), Encoding.UTF8.GetBytes("same-content-bytes"));
        string hevcPath = WriteFileBytes(SubPath("lib", "SeriesA", "02_archive.mp4"), Encoding.UTF8.GetBytes("hevc-content-bytes"));

        // Ignored entries: skip dir, dotfile, .dlstate.json partial.
        WriteFileBytes(SubPath("lib", "state", "ignored.mp4"), Encoding.UTF8.GetBytes("skip-me"));
        WriteFileBytes(SubPath("lib", "SeriesA", ".hidden.mp4"), Encoding.UTF8.GetBytes("skip-me"));
        string partial = WriteFileBytes(SubPath("lib", "SeriesA", "downloading.mp4"), Encoding.UTF8.GetBytes("partial"));
        WriteFileBytes(partial + ".dlstate.json", Encoding.UTF8.GetBytes("{}"));

        // Stale unreferenced JPGs to be pruned.
        string staleThumb = WriteFileBytes(Path.Combine(thumbsDir, "deadbeef0000.jpg"), new byte[] { 1, 2, 3 });
        string staleSprite = WriteFileBytes(Path.Combine(spritesDir, "deadbeef0000.jpg"), new byte[] { 1, 2, 3 });

        string keyH264 = ContentFingerprint.ComputeContentKey(h264Path).Key;
        string keyHevc = ContentFingerprint.ComputeContentKey(hevcPath).Key;
        const long hugeSize = 5_368_709_120L; // 5 GiB (> Int32.MaxValue)

        string summariesFile = Path.Combine(dataDir, "summaries.json");
        File.WriteAllText(summariesFile, JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [keyH264] = new { title = "Talk 01", summary = "Summary matched by content key." },
            [keyHevc] = new { title = "Archive 02", summary = "HEVC compatibility check clip." },
        }));

        int thumbCalls = 0;
        var opts = new ManifestBuildOptions
        {
            LibraryRoot = lib,
            DataDir = dataDir,
            SummariesFile = summariesFile,
            LibraryName = "Archive Box",
            LibrarySubtitle = "LAB",
            Concurrency = 2,
            FingerprintProvider = path =>
            {
                if (string.Equals(path, hevcPath, StringComparison.OrdinalIgnoreCase))
                    return (keyHevc, hugeSize, 1700000002L);
                return (keyH264, 12345L, 1700000001L);
            },
            MediaProber = (path, _) =>
            {
                bool isHevc = string.Equals(path, hevcPath, StringComparison.OrdinalIgnoreCase);
                return Task.FromResult<MediaProbeInfo?>(new MediaProbeInfo(
                    Duration: 120.5,
                    Width: 1920,
                    Height: 1080,
                    VCodec: isHevc ? "hevc" : "h264",
                    ACodec: "aac",
                    Fps: 30.0,
                    Bitrate: 3_500_000_000L));
            },
            ThumbnailGenerator = (_, outPath, _, _, _) =>
            {
                Interlocked.Increment(ref thumbCalls);
                File.WriteAllBytes(outPath, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
                return Task.FromResult(true);
            },
            SpriteGenerator = (_, outPath, _, _, _) =>
            {
                File.WriteAllBytes(outPath, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
                return Task.FromResult(true);
            },
        };

        var res1 = await ManifestBuilder.BuildAsync(opts);
        Assert.Equal(3, res1.TotalVideos);
        Assert.Equal(3, res1.Processed);
        Assert.Equal(0, res1.Failed);
        Assert.Equal(2, res1.PrunedImages);
        Assert.Equal(2, res1.SourcesCount);
        Assert.False(File.Exists(staleThumb));
        Assert.False(File.Exists(staleSprite));
        Assert.Equal(3, thumbCalls);

        using (var doc = JsonDocument.Parse(File.ReadAllText(res1.ManifestPath)))
        {
            var root = doc.RootElement;
            Assert.Equal("Archive Box", root.GetProperty("libraryName").GetString());
            Assert.Equal("LAB", root.GetProperty("librarySubtitle").GetString());

            var videos = root.GetProperty("videos").EnumerateArray().ToList();
            Assert.Equal(3, videos.Select(v => v.GetProperty("id").GetString()).Distinct(StringComparer.Ordinal).Count());

            var hevc = videos.Single(v => v.GetProperty("vcodec").GetString() == "hevc");
            Assert.Equal(hugeSize, hevc.GetProperty("size").GetInt64());
            Assert.Equal(3_500_000_000L, hevc.GetProperty("bitrate").GetInt64());
            Assert.False(hevc.GetProperty("browserCompatible").GetBoolean());
            Assert.False(string.IsNullOrEmpty(hevc.GetProperty("codecWarning").GetString()));
            Assert.Equal("HEVC compatibility check clip.", hevc.GetProperty("summary").GetString());

            var h264Primary = videos.Single(v => v.GetProperty("rel").GetString() == "SeriesA/01_talk.mp4");
            var h264Dup = videos.Single(v => v.GetProperty("rel").GetString() == "SeriesB/01_copy.mp4");
            Assert.True(h264Primary.GetProperty("browserCompatible").GetBoolean());
            Assert.Equal(keyH264, h264Primary.GetProperty("id").GetString());
            Assert.False(h264Primary.GetProperty("isDuplicate").GetBoolean());
            Assert.True(h264Dup.GetProperty("isDuplicate").GetBoolean());
            Assert.NotEqual(h264Primary.GetProperty("id").GetString(), h264Dup.GetProperty("id").GetString());
            Assert.Equal("Summary matched by content key.", h264Dup.GetProperty("summary").GetString());
        }

        // Incremental rebuild reuses all 3 videos without regenerating thumbnails.
        var res2 = await ManifestBuilder.BuildAsync(opts);
        Assert.Equal(3, res2.Reused);
        Assert.Equal(0, res2.Processed);
        Assert.Equal(3, thumbCalls);

        Assert.True(File.Exists(dupPath));
    }

    [Theory]
    [InlineData("h264", true)]
    [InlineData("vp9", true)]
    [InlineData("av1", true)]
    [InlineData("hevc", false)]
    [InlineData("h265", false)]
    [InlineData("mpeg4", false)]
    [InlineData("wmv3", false)]
    [InlineData("mpeg2video", false)]
    public void ManifestBuilder_EvaluateBrowserCompatibility_ReportsExpectedCodecFlags(string codec, bool expectedCompatible)
    {
        var (compat, warning) = ManifestBuilder.EvaluateBrowserCompatibility(codec);
        Assert.Equal(expectedCompatible, compat);
        if (expectedCompatible)
            Assert.Null(warning);
        else
            Assert.False(string.IsNullOrWhiteSpace(warning));
    }
}
