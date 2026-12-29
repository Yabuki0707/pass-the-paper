using System.Text;
using System.Text.Json;
using Nwzl.Core.Common;
using Nwzl.Core.Config;
using Nwzl.Core.Media;

namespace Nwzl.Core.Tests;

public sealed class MediaV11Tests : IDisposable
{
    private readonly string _root;

    public MediaV11Tests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nwzl-media-v11-tests-" + Guid.NewGuid().ToString("N"));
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
    // DedupeTool tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DedupeTool_DryRun_ReportsExactDuplicatesAndReclaimableBytes_WithoutMoving()
    {
        string lib = SubPath("lib");
        byte[] dupBytes = Encoding.UTF8.GetBytes("exact-duplicate-video-content-1234567890");
        string keeperPath = WriteFileBytes(SubPath("lib", "SeriesA", "talk.mp4"), dupBytes);
        string dupPath = WriteFileBytes(SubPath("lib", "SeriesB", "talk (dup).mp4"), dupBytes);
        WriteFileBytes(SubPath("lib", "SeriesA", "unique.mp4"), Encoding.UTF8.GetBytes("unique-video"));

        // Ignored files: skip dir, dotfile, partial download with .dlstate.json
        WriteFileBytes(SubPath("lib", "state", "ignored.mp4"), dupBytes);
        WriteFileBytes(SubPath("lib", "SeriesA", ".hidden.mp4"), dupBytes);
        string partial = WriteFileBytes(SubPath("lib", "SeriesA", "partial.mp4"), dupBytes);
        WriteFileBytes(partial + ".dlstate.json", Encoding.UTF8.GetBytes("{}"));

        // Large files (> 2 MiB) sharing identical head/tail 1 MiB but differing in the middle
        int totalLen = (2 * 1024 * 1024) + (256 * 1024);
        byte[] largeA = new byte[totalLen];
        byte[] largeB = new byte[totalLen];
        Random.Shared.NextBytes(largeA);
        Array.Copy(largeA, largeB, largeA.Length);
        largeB[totalLen / 2] ^= 0xAA;
        WriteFileBytes(SubPath("lib", "SeriesA", "bigA.mp4"), largeA);
        WriteFileBytes(SubPath("lib", "SeriesA", "bigB.mp4"), largeB);

        var res = await DedupeTool.RunAsync(new DedupeOptions
        {
            LibraryRoot = lib,
            DryRun = true,
            MoveToTrash = true, // Must still do nothing while DryRun = true
        });

        Assert.True(res.DryRun);
        Assert.Equal(5, res.Scanned); // talk, talk (dup), unique, bigA, bigB
        Assert.Equal(1, res.GroupCount);
        Assert.Equal(1, res.DuplicateFileCount);
        Assert.Equal(dupBytes.LongLength, res.ReclaimableBytes);
        Assert.Equal(0, res.MovedCount);
        Assert.Null(res.TrashDir);
        Assert.Null(res.LogPath);
        Assert.Equal(keeperPath, res.Groups[0].Keeper.FullPath);
        Assert.Equal(dupPath, res.Groups[0].Duplicates[0].FullPath);
        Assert.True(File.Exists(keeperPath));
        Assert.True(File.Exists(dupPath));
        Assert.False(Directory.Exists(Path.Combine(lib, ".nwzl_trash")));
    }

    [Fact]
    public async Task DedupeTool_MoveToTrash_PreservesRelativeStructure_AndWritesUndoLog()
    {
        string lib = SubPath("lib");
        byte[] dupBytes = Encoding.UTF8.GetBytes("move-to-trash-duplicate-content-xyz");
        string keeperPath = WriteFileBytes(SubPath("lib", "Lectures", "01.mp4"), dupBytes);
        string dupPath = WriteFileBytes(SubPath("lib", "Archive", "Sub", "01 (dup).mp4"), dupBytes);
        var fixedTime = new DateTimeOffset(2026, 4, 15, 9, 30, 45, TimeSpan.Zero);

        var res = await DedupeTool.RunAsync(new DedupeOptions
        {
            LibraryRoot = lib,
            DryRun = false,
            MoveToTrash = true,
            Clock = () => fixedTime,
        });

        Assert.False(res.DryRun);
        Assert.Equal(1, res.MovedCount);
        Assert.Equal(dupBytes.LongLength, res.MovedBytes);
        Assert.NotNull(res.TrashDir);
        Assert.NotNull(res.LogPath);

        string expectedTrashPath = Path.Combine(lib, ".nwzl_trash", "20260415-093045", "Archive", "Sub", "01 (dup).mp4");
        Assert.Equal(expectedTrashPath, res.Moves[0].TrashPath);
        Assert.True(File.Exists(keeperPath));
        Assert.False(File.Exists(dupPath));
        Assert.True(File.Exists(expectedTrashPath));
        Assert.True(File.Exists(res.LogPath!));

        var log = JsonSerializer.Deserialize<DedupeLogDocument>(
            File.ReadAllText(res.LogPath!),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(log);
        Assert.Single(log!.Moves);
        Assert.Equal(dupPath, log.Moves[0].OriginalPath);
        Assert.Equal(expectedTrashPath, log.Moves[0].TrashPath);
        Assert.Equal("Lectures/01.mp4", log.Moves[0].KeeperRelativePath);

        // Re-running after move ignores .nwzl_trash and finds no duplicates.
        var res2 = await DedupeTool.RunAsync(new DedupeOptions { LibraryRoot = lib });
        Assert.Equal(1, res2.Scanned);
        Assert.Equal(0, res2.GroupCount);
    }

    [Fact]
    public void DedupeTool_SelectKeeper_AppliesDeterministicPriority()
    {
        var lowResLarge = new DedupeFileInfo("a", "Series/a.mp4", "a.mp4", 9000, 1, 1280, 720, "k", "s");
        var highResSmall = new DedupeFileInfo("b", "Series/b (dup).mp4", "b (dup).mp4", 5000, 1, 1920, 1080, "k", "s");
        Assert.Equal("b", DedupeTool.SelectKeeper(new[] { lowResLarge, highResSmall }).FullPath);

        var sameResLarger = new DedupeFileInfo("c", "Series/c (dup).mp4", "c (dup).mp4", 8000, 1, 1920, 1080, "k", "s");
        Assert.Equal("c", DedupeTool.SelectKeeper(new[] { highResSmall, sameResLarger }).FullPath);

        var cleanLong = new DedupeFileInfo("d", "Z/clean_longer_title.mp4", "clean_longer_title.mp4", 5000, 1, 1920, 1080, "k", "s");
        var dupShort = new DedupeFileInfo("e", "A/x (dup).mp4", "x (dup).mp4", 5000, 1, 1920, 1080, "k", "s");
        Assert.Equal("d", DedupeTool.SelectKeeper(new[] { dupShort, cleanLong }).FullPath);

        var cleanShort = new DedupeFileInfo("f", "Z/short.mp4", "short.mp4", 5000, 1, 1920, 1080, "k", "s");
        Assert.Equal("f", DedupeTool.SelectKeeper(new[] { cleanLong, cleanShort }).FullPath);

        var lexA = new DedupeFileInfo("g", "Alpha/same1.mp4", "same1.mp4", 5000, 1, 1920, 1080, "k", "s");
        var lexB = new DedupeFileInfo("h", "Bravo/same2.mp4", "same2.mp4", 5000, 1, 1920, 1080, "k", "s");
        Assert.Equal("g", DedupeTool.SelectKeeper(new[] { lexB, lexA }).FullPath);
        Assert.Equal("g", DedupeTool.SelectKeeper(new[] { lexA, lexB }).FullPath);
    }

    // -------------------------------------------------------------------------
    // Transcoder tests
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("clip.mp4", "h264", 1080, true, 0, false)]
    [InlineData("clip.mkv", "h264", 1080, true, 0, false)]
    [InlineData("clip.mkv", "h264", 1080, false, 0, true)]
    [InlineData("clip.mp4", "hevc", 1080, true, 0, true)]
    [InlineData("clip.avi", "mpeg2video", 720, true, 0, true)]
    [InlineData("clip.mp4", "h264", 2160, false, 1080, true)]
    [InlineData("clip.mp4", "h264", 720, false, 1080, false)]
    public void Transcoder_ShouldTranscode_FiltersExpectedCodecsContainersAndHeight(
        string fileName,
        string vcodec,
        int height,
        bool onlyIncompatible,
        int maxHeight,
        bool expected)
    {
        var probe = new MediaProbeInfo(60, 1920, height, vcodec, "aac", 30, 1_000_000);
        var (should, _) = Transcoder.ShouldTranscode(fileName, probe, onlyIncompatible, maxHeight);
        Assert.Equal(expected, should);
    }

    [Fact]
    public async Task Transcoder_DryRun_PlansOnlyIncompatibleAndBuildsExactFfmpegArgs()
    {
        string lib = SubPath("lib");
        string h264Path = WriteFileBytes(SubPath("lib", "Series", "01_ok.mp4"), Encoding.UTF8.GetBytes("ok"));
        string hevcPath = WriteFileBytes(SubPath("lib", "Series", "02_hevc.mp4"), Encoding.UTF8.GetBytes("hevc"));
        string mpegPath = WriteFileBytes(SubPath("lib", "Series", "03_old.mkv"), Encoding.UTF8.GetBytes("mpeg"));

        int encoderCalls = 0;
        var res = await Transcoder.RunAsync(new TranscoderOptions
        {
            LibraryRoot = lib,
            DryRun = true,
            OnlyIncompatible = true,
            Crf = 21,
            MaxHeight = 1080,
            AudioBitrate = "192k",
            MediaProber = (path, _) =>
            {
                if (string.Equals(path, h264Path, StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<MediaProbeInfo?>(new MediaProbeInfo(10, 1920, 1080, "h264", "aac", 30, 1000));
                if (string.Equals(path, hevcPath, StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<MediaProbeInfo?>(new MediaProbeInfo(20, 3840, 2160, "hevc", "aac", 30, 2000));
                if (string.Equals(path, mpegPath, StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<MediaProbeInfo?>(new MediaProbeInfo(30, 1280, 720, "mpeg2video", "mp3", 25, 1500));
                return Task.FromResult<MediaProbeInfo?>(null);
            },
            Encoder = (_, _, _, _) =>
            {
                encoderCalls++;
                throw new InvalidOperationException("Encoder must never run in DryRun mode.");
            },
        });

        Assert.True(res.DryRun);
        Assert.Equal(0, encoderCalls);
        Assert.Equal(3, res.Scanned);
        Assert.Equal(2, res.Matched);
        Assert.Equal(2, res.Planned);
        Assert.Equal(1, res.Skipped);
        Assert.Equal(0, res.Failed);

        var hevcPlan = res.Items.Single(i => i.SourceRelativePath == "Series/02_hevc.mp4");
        Assert.Equal("planned", hevcPlan.Status);
        Assert.NotNull(hevcPlan.PlannedArgs);
        string hevcCmd = string.Join(" ", hevcPlan.PlannedArgs!);
        Assert.Contains("-vf scale=-2:1080", hevcCmd, StringComparison.Ordinal);
        Assert.Contains("-c:v libx264 -pix_fmt yuv420p -crf 21 -preset medium -c:a aac -b:a 192k -movflags +faststart", hevcCmd, StringComparison.Ordinal);
        Assert.EndsWith("02_hevc.h264.mp4", hevcPlan.OutputPath, StringComparison.OrdinalIgnoreCase);

        var mpegPlan = res.Items.Single(i => i.SourceRelativePath == "Series/03_old.mkv");
        Assert.DoesNotContain("-vf", mpegPlan.PlannedArgs!);
        Assert.EndsWith("03_old.mp4", mpegPlan.OutputPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Transcoder_ReplaceMode_BacksUpOriginalOnSuccess_AndNeverDeletesOnFailure()
    {
        string lib = SubPath("lib");
        string reportFile = SubPath("reports", "transcode.jsonl");
        byte[] origOkBytes = Encoding.UTF8.GetBytes("orig-hevc-ok");
        byte[] origFailBytes = Encoding.UTF8.GetBytes("orig-hevc-fail");
        byte[] origBadProbeBytes = Encoding.UTF8.GetBytes("orig-hevc-badprobe");

        string okPath = WriteFileBytes(SubPath("lib", "V", "ok.mp4"), origOkBytes);
        string failPath = WriteFileBytes(SubPath("lib", "V", "fail.mp4"), origFailBytes);
        string badProbePath = WriteFileBytes(SubPath("lib", "V", "badprobe.mp4"), origBadProbeBytes);

        var res = await Transcoder.RunAsync(new TranscoderOptions
        {
            LibraryRoot = lib,
            DryRun = false,
            Replace = true,
            ReportFile = reportFile,
            MediaProber = (path, _) =>
            {
                if (path.Contains(".nwzl_tmp.", StringComparison.OrdinalIgnoreCase))
                {
                    if (path.Contains("badprobe", StringComparison.OrdinalIgnoreCase))
                        return Task.FromResult<MediaProbeInfo?>(new MediaProbeInfo(0, 1280, 720, "hevc", "aac", 30, 1000));
                    return Task.FromResult<MediaProbeInfo?>(new MediaProbeInfo(12.5, 1280, 720, "h264", "aac", 30, 1000));
                }
                return Task.FromResult<MediaProbeInfo?>(new MediaProbeInfo(12.5, 1280, 720, "hevc", "aac", 30, 1000));
            },
            Encoder = (inputPath, tempOut, _, _) =>
            {
                if (string.Equals(inputPath, failPath, StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new ProcessResult(1, "", "boom", false));
                File.WriteAllBytes(tempOut, Encoding.UTF8.GetBytes("encoded-h264-bytes"));
                return Task.FromResult(new ProcessResult(0, "", "", false));
            },
        });

        Assert.Equal(1, res.Transcoded);
        Assert.Equal(2, res.Failed);
        Assert.True(File.Exists(okPath));
        Assert.Equal("encoded-h264-bytes", File.ReadAllText(okPath));
        Assert.True(File.Exists(okPath + ".bak"));
        Assert.Equal(origOkBytes, File.ReadAllBytes(okPath + ".bak"));

        // Failed & bad-probe originals untouched with no .bak created.
        Assert.Equal(origFailBytes, File.ReadAllBytes(failPath));
        Assert.False(File.Exists(failPath + ".bak"));
        Assert.Equal(origBadProbeBytes, File.ReadAllBytes(badProbePath));
        Assert.False(File.Exists(badProbePath + ".bak"));

        // JSONL report written atomically.
        Assert.True(File.Exists(reportFile));
        string[] lines = File.ReadAllLines(reportFile, Encoding.UTF8).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
        Assert.Equal(3, lines.Length);
    }

    // -------------------------------------------------------------------------
    // ManifestBuilder v1.1 tests (subtitles, tags, title precedence)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ManifestBuilder_DiscoversSubtitles_ReadsTags_AndPrefersSummaryTitle()
    {
        string lib = SubPath("lib");
        string dataDir = SubPath("lib", "data");
        Directory.CreateDirectory(dataDir);

        string videoPath = WriteFileBytes(SubPath("lib", "Series A", "讲座 01.mp4"), Encoding.UTF8.GetBytes("vid-main"));
        WriteFileBytes(SubPath("lib", "Series A", "讲座 01.vtt"), Encoding.UTF8.GetBytes("WEBVTT"));
        WriteFileBytes(SubPath("lib", "Series A", "讲座 01.srt"), Encoding.UTF8.GetBytes("1\n00:00:00,000 --> 00:00:01,000\nhi"));
        WriteFileBytes(SubPath("lib", "Series A", "讲座 01.zh-CN.vtt"), Encoding.UTF8.GetBytes("WEBVTT"));
        WriteFileBytes(SubPath("lib", "Series A", "讲座 01.en.srt"), Encoding.UTF8.GetBytes("1\n00:00:00,000 --> 00:00:01,000\nhello"));
        // Unrelated & sibling-video subtitles must NOT attach to "讲座 01.mp4".
        WriteFileBytes(SubPath("lib", "Series A", "讲座 01_extra.vtt"), Encoding.UTF8.GetBytes("WEBVTT"));
        string part2Path = WriteFileBytes(SubPath("lib", "Series A", "讲座 01.part2.mp4"), Encoding.UTF8.GetBytes("vid-part2"));
        WriteFileBytes(SubPath("lib", "Series A", "讲座 01.part2.vtt"), Encoding.UTF8.GetBytes("WEBVTT"));

        string keyMain = ContentFingerprint.ComputeContentKey(videoPath).Key;
        string keyPart2 = ContentFingerprint.ComputeContentKey(part2Path).Key;

        string summariesFile = Path.Combine(dataDir, "summaries.json");
        File.WriteAllText(summariesFile, JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [keyMain] = new
            {
                title = "AI Resolved Title",
                summary = "Rich summary.",
                tags = new[] { " #AI ", "ai", "Lecture" },
            },
            [keyPart2] = new
            {
                title = "   ",
                summary = "",
            },
        }));

        var res = await ManifestBuilder.BuildAsync(new ManifestBuildOptions
        {
            LibraryRoot = lib,
            DataDir = dataDir,
            SummariesFile = summariesFile,
            MediaProber = (_, _) => Task.FromResult<MediaProbeInfo?>(new MediaProbeInfo(60, 1920, 1080, "h264", "aac", 30, 1000)),
            ThumbnailGenerator = (_, outPath, _, _, _) =>
            {
                File.WriteAllBytes(outPath, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
                return Task.FromResult(true);
            },
            SpriteGenerator = (_, outPath, _, _, _) =>
            {
                File.WriteAllBytes(outPath, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
                return Task.FromResult(true);
            },
        });

        using var doc = JsonDocument.Parse(File.ReadAllText(res.ManifestPath));
        var videos = doc.RootElement.GetProperty("videos").EnumerateArray().ToList();

        var main = videos.Single(v => v.GetProperty("rel").GetString() == "Series A/讲座 01.mp4");
        Assert.Equal("AI Resolved Title", main.GetProperty("title").GetString());
        var tags = main.GetProperty("tags").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(new[] { "AI", "Lecture" }, tags);

        var subs = main.GetProperty("subtitles").EnumerateArray().ToList();
        Assert.Equal(4, subs.Count);
        Assert.Equal("und", subs[0].GetProperty("lang").GetString());
        Assert.Equal("vtt", subs[0].GetProperty("format").GetString());
        Assert.Equal("und", subs[1].GetProperty("lang").GetString());
        Assert.Equal("srt", subs[1].GetProperty("format").GetString());
        Assert.Equal("en", subs[2].GetProperty("lang").GetString());
        Assert.Equal("English", subs[2].GetProperty("label").GetString());
        Assert.Equal("zh-CN", subs[3].GetProperty("lang").GetString());
        Assert.Equal("简体中文", subs[3].GetProperty("label").GetString());
        Assert.All(subs, s =>
        {
            string url = s.GetProperty("url").GetString()!;
            Assert.StartsWith("/media/Series%20A/", url, StringComparison.Ordinal);
            Assert.DoesNotContain(" ", url, StringComparison.Ordinal);
            Assert.DoesNotContain("part2", url, StringComparison.Ordinal);
            Assert.DoesNotContain("_extra", url, StringComparison.Ordinal);
        });

        var part2 = videos.Single(v => v.GetProperty("rel").GetString() == "Series A/讲座 01.part2.mp4");
        Assert.Equal("讲座 01.part2", part2.GetProperty("title").GetString()); // falls back to stem when summary title blank
        Assert.Single(part2.GetProperty("subtitles").EnumerateArray());
    }

    // -------------------------------------------------------------------------
    // TitlePipeline v1.1 tests (tags & backward compat)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task TitlePipeline_EnableTags_PersistsNormalizedTagsWithoutModifyingFilenames()
    {
        string lib = SubPath("lib");
        string stateDir = SubPath("state", "titles");
        string summariesFile = SubPath("data", "summaries.json");
        string src = WriteFileBytes(SubPath("lib", "Docs", "01.mp4"), Encoding.UTF8.GetBytes("tagged-video-bytes"));
        string key = ContentFingerprint.ComputeContentKey(src).Key;

        var handler = new FakeHttpHandler();
        handler.Enqueue(200, JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new
                    {
                        content = JsonSerializer.Serialize(new
                        {
                            title = "Harbor Morning",
                            summary = "Quiet boats at sunrise.",
                            evidence = new[] { "pier" },
                            tags = new[] { " #Documentary ", "documentary", "Harbor", "  Sunrise  ", "ExtraTag" },
                        }),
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
                ApiKey = "k",
                EnableTags = true,
                MaxTags = 3,
            },
            LibraryRoot = lib,
            StateDir = stateDir,
            RenameLogFile = SubPath("state", "rename-log.json"),
            SummariesFile = summariesFile,
            HttpClient = client,
            ContactSheetBuilder = (_, _, _) => Task.FromResult<IReadOnlyList<byte[]>>(new[] { new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 } }),
        });

        Assert.Equal(1, res.Succeeded);
        using (var reqDoc = JsonDocument.Parse(handler.Requests[0].Body!))
        {
            var msgs = reqDoc.RootElement.GetProperty("messages");
            Assert.Contains("\"tags\"", msgs[0].GetProperty("content").GetString()!, StringComparison.Ordinal);
            var userContent = msgs[1].GetProperty("content");
            string userText = userContent.ValueKind == JsonValueKind.String
                ? userContent.GetString()!
                : string.Join("\n", userContent.EnumerateArray()
                    .Where(p => p.TryGetProperty("text", out _))
                    .Select(p => p.GetProperty("text").GetString() ?? ""));
            Assert.Contains("Max tags: 3", userText, StringComparison.Ordinal);
        }

        // Filename must never contain tags.
        Assert.True(File.Exists(SubPath("lib", "Docs", "Harbor Morning.mp4")));

        using (var stateDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(stateDir, $"{key}.json"))))
        {
            var tags = stateDoc.RootElement.GetProperty("tags").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Equal(new[] { "Documentary", "Harbor", "Sunrise" }, tags);
        }

        using (var sumDoc = JsonDocument.Parse(File.ReadAllText(summariesFile)))
        {
            var tags = sumDoc.RootElement.GetProperty(key).GetProperty("tags").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Equal(new[] { "Documentary", "Harbor", "Sunrise" }, tags);
        }
    }

    [Fact]
    public async Task TitlePipeline_LegacyCacheWithoutTags_DeserializesCleanly()
    {
        string lib = SubPath("lib");
        string stateDir = SubPath("state", "titles");
        Directory.CreateDirectory(stateDir);
        string src = WriteFileBytes(SubPath("lib", "Docs", "legacy.mp4"), Encoding.UTF8.GetBytes("legacy-cache-video"));
        string key = ContentFingerprint.ComputeContentKey(src).Key;

        // Legacy cache JSON without any "tags" field.
        File.WriteAllText(Path.Combine(stateDir, $"{key}.json"), JsonSerializer.Serialize(new
        {
            contentKey = key,
            status = "ok",
            title = "Legacy Cached Title",
            summary = "Loaded cleanly without tags.",
            promptVersion = 1,
        }));

        var res = await TitlePipeline.RunAsync(new TitlePipelineOptions
        {
            Config = new TitlePipelineConfig { EnableTags = true, MaxTags = 5 },
            LibraryRoot = lib,
            StateDir = stateDir,
            RenameLogFile = SubPath("state", "rename-log.json"),
            SummariesFile = SubPath("data", "summaries.json"),
            ApplyOnly = true,
            DryRun = true,
        });

        Assert.Equal(1, res.Cached);
        Assert.Single(res.DryRunItems);
        Assert.Equal("Legacy Cached Title", res.DryRunItems[0].Title);
        Assert.Null(res.DryRunItems[0].Tags);
    }

    [Fact]
    public void TitlePipeline_ParseLlmJson_HandlesOptionalTagsFlag()
    {
        string raw = "{\"title\":\"Demo\",\"summary\":\"Test\",\"evidence\":[],\"tags\":[\"#Tag1\",\"tag1\",\"  Tag  2 \",\"Tag3\"]}";

        var withoutTags = TitlePipeline.ParseLlmJson(raw);
        Assert.Null(withoutTags.Tags);

        var withTags = TitlePipeline.ParseLlmJson(raw, maxTags: 2);
        Assert.NotNull(withTags.Tags);
        Assert.Equal(new[] { "Tag1", "Tag 2" }, withTags.Tags);
    }

    [Fact]
    public async Task TitlePipeline_PreservesSeriesPrefixes_AndCustomPreservePrefixRules()
    {
        string lib = SubPath("lib");
        string stateDir = SubPath("state", "titles");
        Directory.CreateDirectory(stateDir);

        var cases = new[]
        {
            ("第01期 原始名字.mp4", "海边日出", "第01期 海边日出.mp4"),
            ("第12期 预告 混乱.mp4", "夜晚街头", "第12期 预告 夜晚街头.mp4"),
            ("番外 raw_clip.mp4", "幕后花絮", "番外 幕后花絮.mp4"),
            ("EP03_messy.mp4", "City Lights", "EP03 City Lights.mp4"),
            ("042_plain_num.mp4", "Plain Numeric", "Plain Numeric.mp4"),
            ("2026-05-01_raw.mp4", "Custom Rule Kept", "2026-05-01 Custom Rule Kept.mp4"),
            ("第02期 重复前缀.mp4", "第02期 已经有了", "第02期 已经有了.mp4"),
        };

        for (int i = 0; i < cases.Length; i++)
        {
            var (orig, title, _) = cases[i];
            string p = WriteFileBytes(SubPath("lib", "Series", orig), Encoding.UTF8.GetBytes($"unique-series-video-{i}"));
            string key = ContentFingerprint.ComputeContentKey(p).Key;
            File.WriteAllText(Path.Combine(stateDir, $"{key}.json"), JsonSerializer.Serialize(new
            {
                contentKey = key,
                status = "ok",
                title,
                summary = "s",
                promptVersion = 1,
            }));
        }

        var res = await TitlePipeline.RunAsync(new TitlePipelineOptions
        {
            Config = new TitlePipelineConfig
            {
                PreserveSeriesPrefixes = true,
                NamingRules = new List<NamingRuleConfig>
                {
                    new()
                    {
                        Name = "iso_date_keep",
                        Pattern = @"^(\d{4})-(\d{2})-(\d{2})",
                        Kind = "date",
                        MonthGroup = 2,
                        DayGroup = 3,
                        PreservePrefix = true,
                    },
                },
            },
            LibraryRoot = lib,
            StateDir = stateDir,
            RenameLogFile = SubPath("state", "rename-log.json"),
            SummariesFile = SubPath("data", "summaries.json"),
            ApplyOnly = true,
            DryRun = true,
        });

        Assert.Equal(cases.Length, res.DryRunItems.Count);
        foreach (var (orig, _, expectedNew) in cases)
        {
            var item = res.DryRunItems.Single(x => x.OldRelativePath == $"Series/{orig}");
            Assert.Equal($"Series/{expectedNew}", item.ProposedRelativePath);
        }
    }

    [Fact]
    public void RenameMap_FollowsChainsHandlesCyclesAndRootEntries()
    {
        string logPath = SubPath("state", "rename-log.json");
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        File.WriteAllText(logPath, JsonSerializer.Serialize(new
        {
            entries = new[]
            {
                new { old = "Series/raw.mp4", @new = "Series/mid_title.mp4" },
                new { old = "Series/mid_title.mp4", @new = "Series/第01期 final.mp4" },
                new { old = "Series/cycA.mp4", @new = "Series/cycB.mp4" },
                new { old = "Series/cycB.mp4", @new = "Series/cycA.mp4" },
                new { old = "root_raw.mp4", @new = "root_done.mp4" },
            },
        }));

        var map = Nwzl.Core.Pipeline.RenameMap.Load(logPath);
        Assert.Equal("第01期 final.mp4", map.Resolve("Series", "raw.mp4"));
        Assert.Equal("第01期 final.mp4", map.Resolve("Series", "mid_title.mp4"));
        Assert.Equal("cycA.mp4", map.Resolve("Series", "cycA.mp4"));
        Assert.Equal("root_done.mp4", map.Resolve("", "root_raw.mp4"));
    }

    [Fact]
    public async Task TitlePipeline_PreservedPrefix_DoesNotConsumeMaxTitleLengthBudget()
    {
        string lib = SubPath("lib");
        string stateDir = SubPath("state", "titles");
        Directory.CreateDirectory(stateDir);

        // 38-char pure title ending with '！' (within maxTitleLength=40).
        string pureTitle38 = "晨光海港纪录片 渔船离港穿行薄雾之间 码头灯塔与海鸥剪影交错静谧长镜头画面！";
        Assert.Equal(38, pureTitle38.Length);
        string prefix = "工作室甲 番外"; // 7 chars + 1 space = 8 extra chars -> total 46 > 40!

        // Case 1: already renamed with prefix + full 38-char title, cache stores pure 38-char title.
        string alreadyRenamed = WriteFileBytes(SubPath("lib", "工作室甲", $"{prefix} {pureTitle38}.mp4"), Encoding.UTF8.GetBytes("case-1-already-ok"));
        string key1 = ContentFingerprint.ComputeContentKey(alreadyRenamed).Key;
        File.WriteAllText(Path.Combine(stateDir, $"{key1}.json"), JsonSerializer.Serialize(new
        {
            contentKey = key1,
            status = "ok",
            title = pureTitle38,
            summary = "s",
            promptVersion = 1,
        }));

        // Case 2: already renamed, cache stores the full prefixed 48-char title (7-char prefix + space + exact 40-char body).
        string fullPrefixedTitle = $"{prefix} {pureTitle38}";
        string alreadyRenamed2 = WriteFileBytes(SubPath("lib", "工作室甲", $"{fullPrefixedTitle} 2.mp4"), Encoding.UTF8.GetBytes("case-2-prefixed-cache"));
        string key2 = ContentFingerprint.ComputeContentKey(alreadyRenamed2).Key;
        File.WriteAllText(Path.Combine(stateDir, $"{key2}.json"), JsonSerializer.Serialize(new
        {
            contentKey = key2,
            status = "ok",
            title = $"{fullPrefixedTitle} 2",
            summary = "s",
            promptVersion = 1,
        }));

        // Case 3: file with built-in prefix renamed to a full 40-char title keeps all 40 chars.
        string pureTitle40 = new string('山', 39) + "！";
        Assert.Equal(40, pureTitle40.Length);
        string builtInRaw = WriteFileBytes(SubPath("lib", "工作室甲", "第08期 raw_name.mp4"), Encoding.UTF8.GetBytes("case-3-builtin-40"));
        string key3 = ContentFingerprint.ComputeContentKey(builtInRaw).Key;
        File.WriteAllText(Path.Combine(stateDir, $"{key3}.json"), JsonSerializer.Serialize(new
        {
            contentKey = key3,
            status = "ok",
            title = pureTitle40,
            summary = "s",
            promptVersion = 1,
        }));

        var res = await TitlePipeline.RunAsync(new TitlePipelineOptions
        {
            Config = new TitlePipelineConfig
            {
                MaxTitleLength = 40,
                PreserveSeriesPrefixes = true,
                NamingRules = new List<NamingRuleConfig>
                {
                    new()
                    {
                        Name = "keep_folder_prefix",
                        Pattern = @"^([^\s]+)\s+(?:第\d+期(?:\s*预告)?|番外|\d+月\d+日)(?=$|\s)",
                        Kind = "ep",
                        PreservePrefix = true,
                    },
                },
            },
            LibraryRoot = lib,
            StateDir = stateDir,
            RenameLogFile = SubPath("state", "rename-log.json"),
            SummariesFile = SubPath("data", "summaries.json"),
            ApplyOnly = true,
            DryRun = true,
        });

        Assert.Equal(2, res.Skipped); // Case 1 & Case 2 must NOT be proposed for truncation rename!
        Assert.Single(res.DryRunItems);
        Assert.Equal($"工作室甲/第08期 {pureTitle40}.mp4", res.DryRunItems[0].ProposedRelativePath);
    }

    [Fact]
    public async Task TitlePipeline_PrefixFormat_GeneratesFolderEpisodeDateAndExtraPrefixes()
    {
        string lib = SubPath("lib");
        string stateDir = SubPath("state", "titles");
        Directory.CreateDirectory(stateDir);

        var items = new[]
        {
            // Raw file without any prefix -> generated via {folder} 第{ep:02d}期 (Python-style format)
            ("工作室甲", "demo_source_50_4907.mp4", "城市黄昏延时摄影", "工作室甲/工作室甲 第50期 城市黄昏延时摄影.mp4"),
            // Single-digit episode zero-padded via {ep:00}
            ("工作室甲", "demo_source_5_1001.mp4", "海岸线航拍", "工作室甲/工作室甲 第05期 海岸线航拍.mp4"),
            // Nested directory -> {folder} uses immediate parent directory name (系列乙)
            ("Group/系列乙", "ep7_preview.mp4", "幕后花絮预告", "Group/系列乙/系列乙 第07期 预告 幕后花絮预告.mp4"),
            // Date rule -> {folder} {month}月{day}日
            ("系列丙", "clip_3_14.mp4", "春日公园漫步", "系列丙/系列丙 3月14日 春日公园漫步.mp4"),
            // Extra rule -> {folder} 番外
            ("工作室甲", "bonus_bts.mp4", "灯光调试记录", "工作室甲/工作室甲 番外 灯光调试记录.mp4"),
            // Already-renamed file hits preservePrefix rule first -> not overwritten by prefixFormat
            ("工作室甲", "工作室甲 番外 demo_source_99_1111.mp4", "已有完整标题！", "工作室甲/工作室甲 番外 已有完整标题！.mp4"),
            // Root-level file -> empty {folder} trimmed cleanly with no leading space
            ("", "demo_source_3_2222.mp4", "根目录样片", "第03期 根目录样片.mp4"),
            // Missing required capture group -> rule skipped safely, falls back to bare title
            ("系列丙", "no_digits_here.mp4", "无期号记录", "系列丙/无期号记录.mp4"),
        };

        for (int i = 0; i < items.Length; i++)
        {
            var (folder, fileName, title, _) = items[i];
            string full = string.IsNullOrEmpty(folder)
                ? SubPath("lib", fileName)
                : SubPath(new[] { "lib" }.Concat(folder.Split('/')).Append(fileName).ToArray());
            string p = WriteFileBytes(full, Encoding.UTF8.GetBytes($"prefix-format-video-{i}"));
            string key = ContentFingerprint.ComputeContentKey(p).Key;
            File.WriteAllText(Path.Combine(stateDir, $"{key}.json"), JsonSerializer.Serialize(new
            {
                contentKey = key,
                status = "ok",
                title,
                summary = "s",
                promptVersion = 1,
            }));
        }

        var res = await TitlePipeline.RunAsync(new TitlePipelineOptions
        {
            Config = new TitlePipelineConfig
            {
                PreserveSeriesPrefixes = true,
                NamingRules = new List<NamingRuleConfig>
                {
                    new()
                    {
                        Name = "keep_existing",
                        Pattern = @"^([^\s]+)\s+(?:第\d+期(?:\s*预告)?|番外|\d+月\d+日)(?=$|\s)",
                        Kind = "ep",
                        PreservePrefix = true,
                    },
                    new()
                    {
                        Name = "ep_preview",
                        Pattern = @"(?i)ep(\d+)_preview",
                        Kind = "ep_preview",
                        EpisodeGroup = 1,
                        PrefixFormat = "{folder} 第{ep:00}期 预告",
                    },
                    new()
                    {
                        Name = "date_clip",
                        Pattern = @"clip_(\d{1,2})_(\d{1,2})",
                        Kind = "date",
                        MonthGroup = 1,
                        DayGroup = 2,
                        PrefixFormat = "{folder} {month}月{day}日",
                    },
                    new()
                    {
                        Name = "raw_source_ep",
                        Pattern = @"_(\d+)_\d+$",
                        Kind = "ep",
                        EpisodeGroup = 1,
                        PrefixFormat = "{folder} 第{ep:02d}期",
                    },
                    new()
                    {
                        Name = "extra_clip",
                        Pattern = @"(?i)bonus",
                        Kind = "extra",
                        PrefixFormat = "{folder} 番外",
                    },
                    new()
                    {
                        Name = "missing_group_guard",
                        Pattern = @"no_digits_here",
                        Kind = "ep",
                        EpisodeGroup = 1,
                        PrefixFormat = "{folder} 第{ep:00}期",
                    },
                },
            },
            LibraryRoot = lib,
            StateDir = stateDir,
            RenameLogFile = SubPath("state", "rename-log.json"),
            SummariesFile = SubPath("data", "summaries.json"),
            ApplyOnly = true,
            DryRun = true,
        });

        Assert.Equal(items.Length, res.DryRunItems.Count);
        foreach (var (folder, fileName, _, expectedNewRel) in items)
        {
            string oldRel = string.IsNullOrEmpty(folder) ? fileName : $"{folder}/{fileName}";
            var actual = res.DryRunItems.Single(x => x.OldRelativePath == oldRel);
            Assert.Equal(expectedNewRel, actual.ProposedRelativePath);
        }
    }

    [Theory]
    [InlineData("low", "low")]
    [InlineData("  none  ", "none")]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    public async Task TitlePipeline_ReasoningEffort_IncludedOnlyWhenNonBlank(string? configured, string? expectedSent)
    {
        string lib = SubPath("lib");
        string stateDir = SubPath("state", "titles");
        string summariesFile = SubPath("data", "summaries.json");
        WriteFileBytes(SubPath("lib", "Docs", "01.mp4"), Encoding.UTF8.GetBytes($"reasoning-test-{configured ?? "null"}"));

        var handler = new FakeHttpHandler();
        handler.Enqueue(200, JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new
                    {
                        reasoning_content = "internal thought ignored by parser",
                        content = JsonSerializer.Serialize(new
                        {
                            title = "Sample Title",
                            summary = "Sample summary.",
                            evidence = new[] { "frame" },
                        }),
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
                ApiKey = "k",
                ReasoningEffort = configured,
            },
            LibraryRoot = lib,
            StateDir = stateDir,
            RenameLogFile = SubPath("state", "rename-log.json"),
            SummariesFile = summariesFile,
            HttpClient = client,
            ContactSheetBuilder = (_, _, _) => Task.FromResult<IReadOnlyList<byte[]>>(new[] { new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 } }),
        });

        Assert.Equal(1, res.Succeeded);
        using var reqDoc = JsonDocument.Parse(handler.Requests[0].Body!);
        bool hasField = reqDoc.RootElement.TryGetProperty("reasoning_effort", out var effortEl);
        if (expectedSent is null)
        {
            Assert.False(hasField);
        }
        else
        {
            Assert.True(hasField);
            Assert.Equal(expectedSent, effortEl.GetString());
        }
    }

    [Fact]
    public async Task TitlePipeline_DuplicateSiblings_DoNotSwapRolesOrTruncateTitleOnReRun()
    {
        string lib = SubPath("lib");
        string stateDir = SubPath("state", "titles");
        Directory.CreateDirectory(stateDir);

        // Exact 40-char title: adding " (dup)" must NOT truncate the title body,
        // and re-running after apply must NOT swap primary <-> (dup) even though ' ' (0x20) < '.' (0x2E).
        string title40 = new string('云', 39) + "！";
        Assert.Equal(40, title40.Length);

        byte[] content = Encoding.UTF8.GetBytes("dup-churn-same-content-payload");
        string rawLater = WriteFileBytes(SubPath("lib", "Docs", "z_older.mp4"), content);
        string rawEarlier = WriteFileBytes(SubPath("lib", "Docs", "a_newer.mp4"), content);
        File.SetLastWriteTimeUtc(rawLater, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(rawEarlier, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));

        string key = ContentFingerprint.ComputeContentKey(rawLater).Key;
        File.WriteAllText(Path.Combine(stateDir, $"{key}.json"), JsonSerializer.Serialize(new
        {
            contentKey = key,
            status = "ok",
            title = title40,
            summary = "s",
            promptVersion = 1,
        }));

        var opts = new TitlePipelineOptions
        {
            Config = new TitlePipelineConfig { MaxTitleLength = 40 },
            LibraryRoot = lib,
            StateDir = stateDir,
            RenameLogFile = SubPath("state", "rename-log.json"),
            SummariesFile = SubPath("data", "summaries.json"),
            ApplyOnly = true,
            DryRun = false,
        };

        var applyRes = await TitlePipeline.RunAsync(opts);
        Assert.Equal(2, applyRes.Renamed);
        Assert.Equal(0, applyRes.Pending);

        string expectedPrimary = SubPath("lib", "Docs", $"{title40}.mp4");
        string expectedDup = SubPath("lib", "Docs", $"{title40} (dup).mp4");
        Assert.True(File.Exists(expectedPrimary));
        Assert.True(File.Exists(expectedDup));
        // Oldest mtime ("z_older.mp4") became primary despite sorting after "a_newer.mp4".
        Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(expectedPrimary));
        Assert.Equal(new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(expectedDup));

        // Second dry-run must settle at 0 items and 0 pending (no role swap churn).
        opts.DryRun = true;
        var dryRes1 = await TitlePipeline.RunAsync(opts);
        Assert.Empty(dryRes1.DryRunItems);
        Assert.Equal(0, dryRes1.Pending);
        Assert.Equal(2, dryRes1.Scanned);
        Assert.Equal(1, dryRes1.Cached);

        // Even if the existing "(dup)" file happens to have an earlier mtime, it must remain "(dup)" with 0 churn.
        File.SetLastWriteTimeUtc(expectedDup, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var dryRes2 = await TitlePipeline.RunAsync(opts);
        Assert.Empty(dryRes2.DryRunItems);
        Assert.Equal(0, dryRes2.Pending);
    }

    [Fact]
    public async Task TitlePipeline_PendingCountsUniqueUncachedKeysNotFileMinusCached()
    {
        string lib = SubPath("lib");
        string stateDir = SubPath("state", "titles");
        Directory.CreateDirectory(stateDir);

        // 4 files, 2 unique ContentKeys:
        // - keyA (2 duplicate files) is cached
        // - keyB (2 duplicate files) is uncached
        byte[] contentA = Encoding.UTF8.GetBytes("pending-count-group-a");
        byte[] contentB = Encoding.UTF8.GetBytes("pending-count-group-b");
        string a1 = WriteFileBytes(SubPath("lib", "Docs", "a1.mp4"), contentA);
        WriteFileBytes(SubPath("lib", "Docs", "a2.mp4"), contentA);
        WriteFileBytes(SubPath("lib", "Docs", "b1.mp4"), contentB);
        WriteFileBytes(SubPath("lib", "Docs", "b2.mp4"), contentB);

        string keyA = ContentFingerprint.ComputeContentKey(a1).Key;
        File.WriteAllText(Path.Combine(stateDir, $"{keyA}.json"), JsonSerializer.Serialize(new
        {
            contentKey = keyA,
            status = "ok",
            title = "Group A",
            summary = "s",
            promptVersion = 1,
        }));

        var res = await TitlePipeline.RunAsync(new TitlePipelineOptions
        {
            Config = new TitlePipelineConfig(),
            LibraryRoot = lib,
            StateDir = stateDir,
            RenameLogFile = SubPath("state", "rename-log.json"),
            SummariesFile = SubPath("data", "summaries.json"),
            ApplyOnly = true,
            DryRun = true,
        });

        Assert.Equal(4, res.Scanned);
        Assert.Equal(1, res.Cached);
        Assert.Equal(0, res.Todo);    // ApplyOnly schedules 0 LLM calls
        Assert.Equal(1, res.Pending); // Exactly 1 unique uncached key (NOT 4 - 1 = 3)
    }
}
