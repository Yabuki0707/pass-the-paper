using System.Text;
using System.Text.Json;
using Nwzl.Core.Common;
using Nwzl.Core.Config;
using Nwzl.Core.Media;
using Nwzl.Core.Pipeline;

namespace Nwzl.Core.Tests;

public sealed class MediaV114Tests : IDisposable
{
    private readonly string _root;

    public MediaV114Tests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nwzl-media-v114-tests-" + Guid.NewGuid().ToString("N"));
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

    private static string WriteText(string path, string content)
        => WriteFileBytes(path, Encoding.UTF8.GetBytes(content));

    private static DedupeLogDocument ReadDedupeLog(string path)
        => JsonSerializer.Deserialize<DedupeLogDocument>(
               File.ReadAllText(path),
               new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
           ?? throw new InvalidOperationException("Failed to deserialize dedupe log.");

    // -------------------------------------------------------------------------
    // DedupeTool.RestoreAsync tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DedupeRestore_DryRun_LeavesFilesUntouched_ThenApplyRestoresAndRecreatesDir_AndIsIdempotent()
    {
        string lib = SubPath("lib");
        byte[] dupBytes = Encoding.UTF8.GetBytes("sample-clip-duplicate-payload-001");
        WriteFileBytes(SubPath("lib", "SeriesA", "clip_a.mp4"), dupBytes);
        string dupPath = WriteFileBytes(SubPath("lib", "Archive", "Nested", "clip_a (dup).mp4"), dupBytes);
        var fixedTime = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

        var moveRes = await DedupeTool.RunAsync(new DedupeOptions
        {
            LibraryRoot = lib,
            DryRun = false,
            MoveToTrash = true,
            Clock = () => fixedTime,
        });

        Assert.Equal(1, moveRes.MovedCount);
        Assert.False(File.Exists(dupPath));

        // Remove the now-empty parent directory to verify restore recreates it.
        Directory.Delete(SubPath("lib", "Archive", "Nested"), recursive: true);
        Directory.Delete(SubPath("lib", "Archive"), recursive: true);
        Assert.False(Directory.Exists(SubPath("lib", "Archive")));

        // Dry-run must leave disk and log untouched.
        var dry = await DedupeTool.RestoreAsync(new DedupeRestoreOptions
        {
            LibraryRoot = lib,
            DryRun = true,
            Apply = false,
        });

        Assert.True(dry.DryRun);
        Assert.Equal(1, dry.BatchesProcessed);
        Assert.Equal(1, dry.TotalCandidates);
        Assert.Equal(0, dry.RestoredCount);
        Assert.Single(dry.Items);
        Assert.Equal("would_restore", dry.Items[0].Status);
        Assert.False(File.Exists(dupPath));
        Assert.True(File.Exists(moveRes.Moves[0].TrashPath));
        Assert.Null(ReadDedupeLog(moveRes.LogPath!).Moves[0].RestoredAt);

        // Apply restores file, recreates missing parent dir, and writes RestoredAt.
        var applied = await DedupeTool.RestoreAsync(new DedupeRestoreOptions
        {
            LibraryRoot = lib,
            Apply = true,
        });

        Assert.False(applied.DryRun);
        Assert.Equal(1, applied.RestoredCount);
        Assert.Equal(dupBytes.LongLength, applied.RestoredBytes);
        Assert.Equal(0, applied.SkippedCount);
        Assert.Equal(0, applied.FailedCount);
        Assert.Equal("restored", applied.Items[0].Status);
        Assert.True(File.Exists(dupPath));
        Assert.Equal(dupBytes, File.ReadAllBytes(dupPath));
        Assert.False(File.Exists(moveRes.Moves[0].TrashPath));
        Assert.False(string.IsNullOrWhiteSpace(ReadDedupeLog(moveRes.LogPath!).Moves[0].RestoredAt));

        // Re-running restore is idempotent.
        var rerun = await DedupeTool.RestoreAsync(new DedupeRestoreOptions
        {
            LibraryRoot = lib,
            Apply = true,
        });

        Assert.Equal(0, rerun.TotalCandidates);
        Assert.Equal(0, rerun.RestoredCount);
        Assert.Equal(0, rerun.FailedCount);
        Assert.Empty(rerun.Items);
    }

    [Fact]
    public async Task DedupeRestore_ConflictSkipsWithoutOverwriting_AndMissingTrashIsSkipped()
    {
        string lib = SubPath("lib");
        string batchDir = SubPath("lib", ".nwzl_trash", "20260602-120000");
        string logPath = Path.Combine(batchDir, "dedupe-log.json");

        string conflictOrig = WriteText(SubPath("lib", "S1", "clip_conflict.mp4"), "existing-user-content");
        string conflictTrash = WriteText(Path.Combine(batchDir, "S1", "clip_conflict.mp4"), "trashed-copy");

        string missingOrig = SubPath("lib", "S1", "clip_missing.mp4");
        string missingTrash = Path.Combine(batchDir, "S1", "clip_missing.mp4");

        var doc = new DedupeLogDocument
        {
            Version = 1,
            CreatedAt = "2026-06-02T12:00:00Z",
            LibraryRoot = lib,
            TrashDir = batchDir,
            Moves = new List<DedupeMoveEntry>
            {
                new(conflictOrig, "S1/clip_conflict.mp4", conflictTrash, "k1", "s1", 12, "S1/keeper.mp4", "2026-06-02T12:00:00Z"),
                new(missingOrig, "S1/clip_missing.mp4", missingTrash, "k2", "s2", 10, "S1/keeper.mp4", "2026-06-02T12:00:00Z"),
            },
        };
        AtomicFile.WriteJson(logPath, doc);

        var res = await DedupeTool.RestoreAsync(new DedupeRestoreOptions
        {
            LibraryRoot = lib,
            Apply = true,
        });

        Assert.Equal(2, res.TotalCandidates);
        Assert.Equal(0, res.RestoredCount);
        Assert.Equal(2, res.SkippedCount);
        Assert.Equal(0, res.FailedCount);
        Assert.Contains(res.Items, i => i.OriginalPath == missingOrig && i.Status == "missing_trash");
        Assert.Contains(res.Items, i => i.OriginalPath == conflictOrig && i.Status == "skipped_conflict");
        Assert.Equal("existing-user-content", File.ReadAllText(conflictOrig));
        Assert.True(File.Exists(conflictTrash));
    }

    [Fact]
    public async Task DedupeRestore_All_RestoresMultipleBatches_AndBatchFilterSelectsOne()
    {
        string lib = SubPath("lib");
        byte[] b1 = Encoding.UTF8.GetBytes("batch-one-dup-payload");
        byte[] b2 = Encoding.UTF8.GetBytes("batch-two-dup-payload");

        WriteFileBytes(SubPath("lib", "A", "sample_01.mp4"), b1);
        string dup1 = WriteFileBytes(SubPath("lib", "B", "sample_01 (dup).mp4"), b1);
        var resMove1 = await DedupeTool.RunAsync(new DedupeOptions
        {
            LibraryRoot = lib,
            DryRun = false,
            MoveToTrash = true,
            Clock = () => new DateTimeOffset(2026, 6, 1, 8, 0, 0, TimeSpan.Zero),
        });

        WriteFileBytes(SubPath("lib", "A", "sample_02.mp4"), b2);
        string dup2 = WriteFileBytes(SubPath("lib", "B", "sample_02 (dup).mp4"), b2);
        var resMove2 = await DedupeTool.RunAsync(new DedupeOptions
        {
            LibraryRoot = lib,
            DryRun = false,
            MoveToTrash = true,
            Clock = () => new DateTimeOffset(2026, 6, 2, 8, 0, 0, TimeSpan.Zero),
        });

        Assert.Equal(1, resMove1.MovedCount);
        Assert.Equal(1, resMove2.MovedCount);

        // --batch filters case-insensitively to only batch 1 (even though batch 2 is newer).
        var batchOnly = await DedupeTool.RestoreAsync(new DedupeRestoreOptions
        {
            LibraryRoot = lib,
            Batch = "20260601-080000",
            DryRun = true,
        });
        Assert.Equal(1, batchOnly.BatchesProcessed);
        Assert.Single(batchOnly.Items);
        Assert.Equal("20260601-080000", batchOnly.Items[0].Batch);

        // --all restores both batches newest-first.
        var allRes = await DedupeTool.RestoreAsync(new DedupeRestoreOptions
        {
            LibraryRoot = lib,
            All = true,
            Apply = true,
        });
        Assert.Equal(2, allRes.BatchesProcessed);
        Assert.Equal(2, allRes.RestoredCount);
        Assert.Equal("20260602-080000", allRes.Items[0].Batch);
        Assert.Equal("20260601-080000", allRes.Items[1].Batch);
        Assert.True(File.Exists(dup1));
        Assert.True(File.Exists(dup2));
    }

    [Fact]
    public async Task DedupeRestore_RejectsPathTraversalOutsideLibraryRoot()
    {
        string lib = SubPath("lib");
        string outside = SubPath("outside_target.mp4");
        string batchDir = SubPath("lib", ".nwzl_trash", "20260603-090000");
        string logPath = Path.Combine(batchDir, "dedupe-log.json");
        string trashFile = WriteText(Path.Combine(batchDir, "escape.mp4"), "payload");

        // Write raw JSON without restoredAt to also verify compatibility with legacy logs.
        WriteText(logPath, JsonSerializer.Serialize(new
        {
            version = 1,
            createdAt = "2026-06-03T09:00:00Z",
            libraryRoot = lib,
            trashDir = batchDir,
            moves = new[]
            {
                new
                {
                    originalPath = outside,
                    originalRelativePath = "../outside_target.mp4",
                    trashPath = trashFile,
                    contentKey = "k1",
                    sha256 = "s1",
                    size = 7L,
                    keeperRelativePath = "A/clip.mp4",
                    movedAt = "2026-06-03T09:00:00Z",
                },
                new
                {
                    originalPath = Path.Combine(lib, "..", "relative_escape.mp4"),
                    originalRelativePath = "../relative_escape.mp4",
                    trashPath = trashFile,
                    contentKey = "k2",
                    sha256 = "s2",
                    size = 7L,
                    keeperRelativePath = "A/clip.mp4",
                    movedAt = "2026-06-03T09:00:00Z",
                },
            },
        }));

        var res = await DedupeTool.RestoreAsync(new DedupeRestoreOptions
        {
            LibraryRoot = lib,
            Apply = true,
        });

        Assert.Equal(0, res.RestoredCount);
        Assert.Equal(2, res.FailedCount);
        Assert.All(res.Items, i => Assert.Equal("failed", i.Status));
        Assert.False(File.Exists(outside));
        Assert.False(File.Exists(SubPath("relative_escape.mp4")));
        Assert.True(File.Exists(trashFile));
    }

    // -------------------------------------------------------------------------
    // TitlePipeline.UndoAsync & RenameMap tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task TitleUndo_RevertsOnlyLatestBatchId_AndSupportsDryRunAndIdempotency()
    {
        string lib = SubPath("lib");
        string logPath = SubPath("state", "rename-log.json");

        string aNow = WriteText(SubPath("lib", "Series", "clip_a_renamed.mp4"), "a");
        string bNow = WriteText(SubPath("lib", "Series", "clip_b_renamed.mp4"), "b");
        string cNow = WriteText(SubPath("lib", "Series", "clip_c_renamed.mp4"), "c");

        WriteText(logPath, JsonSerializer.Serialize(new
        {
            entries = new[]
            {
                new { old = "Series/clip_a.mp4", @new = "Series/clip_a_renamed.mp4", contentKey = "k1", title = "A", renamedAt = "2026-06-01T10:00:00Z", batchId = "batch-1" },
                new { old = "Series/clip_b.mp4", @new = "Series/clip_b_renamed.mp4", contentKey = "k2", title = "B", renamedAt = "2026-06-01T11:00:00Z", batchId = "batch-2" },
                new { old = "Series/clip_c.mp4", @new = "Series/clip_c_renamed.mp4", contentKey = "k3", title = "C", renamedAt = "2026-06-01T11:00:05Z", batchId = "batch-2" },
            },
        }));

        // Dry-run does not touch disk.
        var dry = await TitlePipeline.UndoAsync(new TitleUndoOptions
        {
            LibraryRoot = lib,
            RenameLogFile = logPath,
            DryRun = true,
        });

        Assert.True(dry.DryRun);
        Assert.Equal("batch-2", dry.SelectedBatchId);
        Assert.Equal(2, dry.TotalCandidates);
        Assert.Equal(0, dry.RevertedCount);
        Assert.All(dry.Items, i => Assert.Equal("would_revert", i.Status));
        Assert.True(File.Exists(bNow));
        Assert.True(File.Exists(cNow));

        // Apply reverts only batch-2, leaving batch-1 untouched.
        var applied = await TitlePipeline.UndoAsync(new TitleUndoOptions
        {
            LibraryRoot = lib,
            RenameLogFile = logPath,
            Apply = true,
        });

        Assert.False(applied.DryRun);
        Assert.Equal("batch-2", applied.SelectedBatchId);
        Assert.Equal(2, applied.RevertedCount);
        Assert.Equal(0, applied.FailedCount);
        Assert.True(File.Exists(aNow));
        Assert.False(File.Exists(SubPath("lib", "Series", "clip_a.mp4")));
        Assert.True(File.Exists(SubPath("lib", "Series", "clip_b.mp4")));
        Assert.True(File.Exists(SubPath("lib", "Series", "clip_c.mp4")));

        // RenameMap skips reverted entries and keeps active batch-1 entry.
        var map = RenameMap.Load(logPath);
        Assert.Equal("clip_a_renamed.mp4", map.Resolve("Series", "clip_a.mp4"));
        Assert.Null(map.Resolve("Series", "clip_b.mp4"));
        Assert.Null(map.Resolve("Series", "clip_c.mp4"));
    }

    [Fact]
    public async Task TitleUndo_All_UnwindsMultiStepChain_BackToOriginalName()
    {
        string lib = SubPath("lib");
        string logPath = SubPath("state", "rename-log.json");
        string fileC = WriteText(SubPath("lib", "S", "clip_c.mp4"), "chain-payload");

        WriteText(logPath, JsonSerializer.Serialize(new
        {
            entries = new[]
            {
                new { old = "S/clip_a.mp4", @new = "S/clip_b.mp4", contentKey = "k1", title = "B", renamedAt = "2026-06-01T10:00:00Z", batchId = "b1" },
                new { old = "S/clip_b.mp4", @new = "S/clip_c.mp4", contentKey = "k1", title = "C", renamedAt = "2026-06-01T10:05:00Z", batchId = "b2" },
            },
        }));

        // Dry-run validates the full unwind chain C -> B -> A.
        var dry = await TitlePipeline.UndoAsync(new TitleUndoOptions
        {
            LibraryRoot = lib,
            RenameLogFile = logPath,
            All = true,
            DryRun = true,
        });
        Assert.Equal(2, dry.TotalCandidates);
        Assert.All(dry.Items, i => Assert.Equal("would_revert", i.Status));
        Assert.True(File.Exists(fileC));

        // Apply unwinds C -> B -> A.
        var applied = await TitlePipeline.UndoAsync(new TitleUndoOptions
        {
            LibraryRoot = lib,
            RenameLogFile = logPath,
            All = true,
            Apply = true,
        });
        Assert.Equal(2, applied.RevertedCount);
        Assert.Equal(0, applied.FailedCount);
        Assert.True(File.Exists(SubPath("lib", "S", "clip_a.mp4")));
        Assert.False(File.Exists(SubPath("lib", "S", "clip_b.mp4")));
        Assert.False(File.Exists(fileC));
        Assert.Equal("chain-payload", File.ReadAllText(SubPath("lib", "S", "clip_a.mp4")));

        // Re-running is idempotent.
        var rerun = await TitlePipeline.UndoAsync(new TitleUndoOptions
        {
            LibraryRoot = lib,
            RenameLogFile = logPath,
            All = true,
            Apply = true,
        });
        Assert.Equal(0, rerun.TotalCandidates);
        Assert.Equal(0, rerun.RevertedCount);
    }

    [Fact]
    public async Task TitleUndo_LastCount_Conflict_LegacyGroup_AndTraversalSafety()
    {
        string lib = SubPath("lib");
        string logPath = SubPath("state", "rename-log.json");

        // Legacy entries without BatchId: 2 recent within 10 min, 1 older than 10 min.
        string oldLeg = WriteText(SubPath("lib", "L", "old_leg_new.mp4"), "old");
        WriteText(SubPath("lib", "L", "recent1_new.mp4"), "r1");
        WriteText(SubPath("lib", "L", "recent2_new.mp4"), "r2");

        WriteText(logPath, JsonSerializer.Serialize(new
        {
            entries = new[]
            {
                new { old = "L/old_leg.mp4", @new = "L/old_leg_new.mp4", contentKey = "k0", title = "Old", renamedAt = "2026-06-01T08:00:00Z" },
                new { old = "L/recent1.mp4", @new = "L/recent1_new.mp4", contentKey = "k1", title = "R1", renamedAt = "2026-06-01T10:00:00Z" },
                new { old = "L/recent2.mp4", @new = "L/recent2_new.mp4", contentKey = "k2", title = "R2", renamedAt = "2026-06-01T10:04:00Z" },
            },
        }));

        // --last 1 reverts only recent2.
        var last1 = await TitlePipeline.UndoAsync(new TitleUndoOptions
        {
            LibraryRoot = lib,
            RenameLogFile = logPath,
            LastCount = 1,
            Apply = true,
        });
        Assert.Equal(1, last1.RevertedCount);
        Assert.True(File.Exists(SubPath("lib", "L", "recent2.mp4")));
        Assert.True(File.Exists(SubPath("lib", "L", "recent1_new.mp4")));

        // Default legacy undo reverts recent1, leaving old_leg_new untouched (outside 10 min window).
        var legacyRes = await TitlePipeline.UndoAsync(new TitleUndoOptions
        {
            LibraryRoot = lib,
            RenameLogFile = logPath,
            Apply = true,
        });
        Assert.Equal(1, legacyRes.RevertedCount);
        Assert.True(File.Exists(SubPath("lib", "L", "recent1.mp4")));
        Assert.True(File.Exists(oldLeg));

        // Conflict does not overwrite; traversal is rejected.
        string conflictLog = SubPath("state", "conflict-log.json");
        WriteText(SubPath("lib", "C", "target.mp4"), "do-not-overwrite");
        WriteText(SubPath("lib", "C", "current.mp4"), "renamed");
        WriteText(conflictLog, JsonSerializer.Serialize(new
        {
            entries = new[]
            {
                new { old = "C/target.mp4", @new = "C/current.mp4", contentKey = "k1", title = "T", renamedAt = "2026-06-01T12:00:00Z", batchId = "cb" },
                new { old = "../escape.mp4", @new = "C/current.mp4", contentKey = "k2", title = "E", renamedAt = "2026-06-01T12:00:01Z", batchId = "cb" },
            },
        }));

        var safety = await TitlePipeline.UndoAsync(new TitleUndoOptions
        {
            LibraryRoot = lib,
            RenameLogFile = conflictLog,
            All = true,
            Apply = true,
        });
        Assert.Equal(0, safety.RevertedCount);
        Assert.Equal(1, safety.SkippedCount);
        Assert.Equal(1, safety.FailedCount);
        Assert.Contains(safety.Items, i => i.Status == "skipped_conflict");
        Assert.Contains(safety.Items, i => i.Status == "failed");
        Assert.Equal("do-not-overwrite", File.ReadAllText(SubPath("lib", "C", "target.mp4")));
    }

    [Fact]
    public async Task TitleUndo_CaseOnlyRename_SucceedsWithoutConflict()
    {
        string lib = SubPath("lib");
        string logPath = SubPath("state", "case-log.json");
        WriteText(SubPath("lib", "S", "Sample_01.mp4"), "case-data");

        WriteText(logPath, JsonSerializer.Serialize(new
        {
            entries = new[]
            {
                new { old = "S/sample_01.mp4", @new = "S/Sample_01.mp4", contentKey = "k1", title = "S", renamedAt = "2026-06-01T12:00:00Z", batchId = "b1" },
            },
        }));

        var res = await TitlePipeline.UndoAsync(new TitleUndoOptions
        {
            LibraryRoot = lib,
            RenameLogFile = logPath,
            Apply = true,
        });

        Assert.Equal(1, res.RevertedCount);
        Assert.Equal(0, res.SkippedCount);
        Assert.Equal(0, res.FailedCount);
        Assert.Contains("sample_01.mp4", Directory.EnumerateFiles(SubPath("lib", "S")).Select(Path.GetFileName), StringComparer.Ordinal);
    }

    [Fact]
    public void RenameMap_SkipsEntriesWithRevertedAt()
    {
        string logPath = SubPath("rename-log.json");
        WriteText(logPath, """
        {
          "entries": [
            { "old": "S/a.mp4", "new": "S/a_new.mp4", "revertedAt": "2026-06-01T12:00:00Z" },
            { "old": "S/b.mp4", "new": "S/b_new.mp4" },
            { "old": "S/c.mp4", "new": "S/c_new.mp4", "revertedAt": null }
          ]
        }
        """);

        var map = RenameMap.Load(logPath);
        Assert.Equal(2, map.Count);
        Assert.Null(map.Resolve("S", "a.mp4"));
        Assert.Equal("b_new.mp4", map.Resolve("S", "b.mp4"));
        Assert.Equal("c_new.mp4", map.Resolve("S", "c.mp4"));
    }

    // -------------------------------------------------------------------------
    // Transcoder hwaccel tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Transcoder_ResolveVideoEncoder_RespectsAutoPriority_AndCpuSkipsProbe()
    {
        int probeCalls = 0;

        // Default cpu does not probe encoders.
        string cpuEnc = await Transcoder.ResolveVideoEncoderAsync(new TranscoderOptions
        {
            HwAccel = "cpu",
            EncoderListProvider = (_, _) =>
            {
                probeCalls++;
                return Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { "h264_nvenc" });
            },
        });
        Assert.Equal("libx264", cpuEnc);
        Assert.Equal(0, probeCalls);

        // auto order: nvenc > qsv > vaapi > libx264
        Assert.Equal("h264_nvenc", await ResolveWith("auto", "h264_vaapi", "h264_qsv", "h264_nvenc"));
        Assert.Equal("h264_qsv", await ResolveWith("auto", "h264_vaapi", "h264_qsv"));
        Assert.Equal("h264_vaapi", await ResolveWith("auto", "h264_vaapi"));
        Assert.Equal("libx264", await ResolveWith("auto", "libx264"));

        // Explicit modes fall back to libx264 if absent.
        Assert.Equal("h264_qsv", await ResolveWith("qsv", "h264_qsv", "h264_nvenc"));
        Assert.Equal("libx264", await ResolveWith("nvenc", "h264_vaapi"));

        // Unknown value throws ArgumentException.
        await Assert.ThrowsAsync<ArgumentException>(() => Transcoder.ResolveVideoEncoderAsync(new TranscoderOptions
        {
            HwAccel = "invalid_hw",
        }));

        // Probe error falls back cleanly to libx264.
        string errFallback = await Transcoder.ResolveVideoEncoderAsync(new TranscoderOptions
        {
            HwAccel = "auto",
            EncoderListProvider = (_, _) => throw new InvalidOperationException("ffmpeg probe failed"),
        });
        Assert.Equal("libx264", errFallback);

        static Task<string> ResolveWith(string hwAccel, params string[] encoders)
            => Transcoder.ResolveVideoEncoderAsync(new TranscoderOptions
            {
                HwAccel = hwAccel,
                EncoderListProvider = (_, _) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(encoders)),
            });
    }

    [Fact]
    public void Transcoder_ParseAvailableEncoders_ExtractsEncoderNames()
    {
        const string sample = """
         Encoders:
         V..... = Video
         A..... = Audio
         ------
         V....D libx264              libx264 H.264 / AVC
         V....D h264_nvenc           NVIDIA NVENC H.264 encoder
         V..... h264_qsv             Intel Quick Sync Video
         V....D h264_vaapi           H.264/AVC (VAAPI)
         A....D aac                  AAC (Advanced Audio Coding)
        """;

        var set = Transcoder.ParseAvailableEncoders(sample);
        Assert.Contains("libx264", set);
        Assert.Contains("h264_nvenc", set);
        Assert.Contains("h264_qsv", set);
        Assert.Contains("h264_vaapi", set);
        Assert.Contains("aac", set);
        Assert.DoesNotContain("Video", set);
    }

    [Fact]
    public void Transcoder_BuildFfmpegArgs_PerEncoder_AndVaapiMergesSingleVfBeforeInput()
    {
        var opts = new TranscoderOptions { Crf = 22, MaxHeight = 1080, AudioBitrate = "160k", VaapiDevice = "/dev/dri/renderD129" };

        // VAAPI: -vaapi_device before -i, single -vf combining scale + format=nv12,hwupload, -qp 22.
        var vaapiArgs = Transcoder.BuildFfmpegArgs("in.mkv", "out.mp4", 2160, opts, "h264_vaapi").ToList();
        int devIdx = vaapiArgs.IndexOf("-vaapi_device");
        int inputIdx = vaapiArgs.IndexOf("-i");
        Assert.True(devIdx >= 0 && devIdx < inputIdx);
        Assert.Equal("/dev/dri/renderD129", vaapiArgs[devIdx + 1]);
        Assert.Equal(1, vaapiArgs.Count(a => a == "-vf"));
        int vfIdx = vaapiArgs.IndexOf("-vf");
        Assert.Equal("scale=-2:1080,format=nv12,hwupload", vaapiArgs[vfIdx + 1]);
        Assert.Contains("-c:v h264_vaapi -qp 22", string.Join(" ", vaapiArgs), StringComparison.Ordinal);

        // NVENC
        var nvencCmd = string.Join(" ", Transcoder.BuildFfmpegArgs("in.mkv", "out.mp4", 720, opts, "h264_nvenc"));
        Assert.Contains("-c:v h264_nvenc -pix_fmt yuv420p -preset p4 -rc vbr -cq 22", nvencCmd, StringComparison.Ordinal);

        // QSV
        var qsvCmd = string.Join(" ", Transcoder.BuildFfmpegArgs("in.mkv", "out.mp4", 720, opts, "h264_qsv"));
        Assert.Contains("-c:v h264_qsv -pix_fmt nv12 -global_quality 22", qsvCmd, StringComparison.Ordinal);

        // libx264 default
        var cpuCmd = string.Join(" ", Transcoder.BuildFfmpegArgs("in.mkv", "out.mp4", 720, opts));
        Assert.Contains("-c:v libx264 -pix_fmt yuv420p -crf 22 -preset medium", cpuCmd, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Transcoder_RuntimeHwAccelFailure_EmitsFallbackAndSucceedsWithLibx264()
    {
        string lib = SubPath("lib");
        string input = WriteText(SubPath("lib", "V", "clip_a.mp4"), "hevc-input");
        var events = new List<TranscodeProgressEvent>();
        var usedEncoders = new List<string>();

        var res = await Transcoder.RunAsync(new TranscoderOptions
        {
            LibraryRoot = lib,
            DryRun = false,
            HwAccel = "nvenc",
            EncoderListProvider = (_, _) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { "h264_nvenc" }),
            OnProgress = ev => events.Add(ev),
            MediaProber = (path, _) =>
            {
                if (string.Equals(path, input, StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<MediaProbeInfo?>(new MediaProbeInfo(10, 1920, 1080, "hevc", "aac", 30, 1000));
                return Task.FromResult<MediaProbeInfo?>(new MediaProbeInfo(10, 1920, 1080, "h264", "aac", 30, 900));
            },
            Encoder = (_, tempOut, args, _) =>
            {
                int cvIdx = args.ToList().IndexOf("-c:v");
                string enc = args[cvIdx + 1];
                usedEncoders.Add(enc);

                if (enc == "h264_nvenc")
                    return Task.FromResult(new ProcessResult(1, "", "CUDA device unavailable", false));

                File.WriteAllText(tempOut, "encoded-with-libx264");
                return Task.FromResult(new ProcessResult(0, "", "", false));
            },
        });

        Assert.Equal("h264_nvenc", res.SelectedEncoder);
        Assert.Equal(1, res.Transcoded);
        Assert.Equal(0, res.Failed);
        Assert.Equal(new[] { "h264_nvenc", "libx264" }, usedEncoders);
        Assert.Contains(events, e => e.Type == "fallback" && e.Reason == "h264_nvenc");
        Assert.Equal("libx264", res.Items[0].VideoEncoder);
        Assert.True(File.Exists(res.Items[0].OutputPath));
    }

    [Fact]
    public void TranscoderOptions_FromConfig_CopiesTranscodeSettings()
    {
        var cfg = new NwzlConfig
        {
            LibraryRoot = _root,
            Transcode = new TranscodeConfig
            {
                HwAccel = "qsv",
                Crf = 19,
                VaapiDevice = "/dev/dri/renderD130",
            },
        };

        var opts = TranscoderOptions.FromConfig(cfg);
        Assert.Equal("qsv", opts.HwAccel);
        Assert.Equal(19, opts.Crf);
        Assert.Equal("/dev/dri/renderD130", opts.VaapiDevice);
    }
}
