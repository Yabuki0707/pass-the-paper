using Nwzl.Core.Download;

namespace Nwzl.Core.Tests;

public class DownloadStateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nwzl-tests-" + Guid.NewGuid().ToString("N"));

    public DownloadStateTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Loads_legacy_dlstate_format()
    {
        var path = Path.Combine(_dir, "f.mp4.dlstate.json");
        File.WriteAllText(path, """{"size": 1000000, "blockSize": 262144, "done": [0, 1, 2]}""");
        var st = DownloadState.Load(path, 1000000);
        Assert.NotNull(st);
        Assert.Equal(1000000, st!.Size);
        Assert.Equal(262144, st.BlockSize);
        Assert.Equal(new[] { 0, 1, 2 }, st.Done.OrderBy(x => x));
    }

    [Fact]
    public void Rejects_state_with_size_mismatch()
    {
        var path = Path.Combine(_dir, "f.mp4.dlstate.json");
        File.WriteAllText(path, """{"size": 999, "blockSize": 262144, "done": [0]}""");
        Assert.Null(DownloadState.Load(path, 1000000));
    }

    [Fact]
    public void Creates_fresh_state_with_computed_block_size()
    {
        var st = DownloadState.Create(1000000, 16);
        Assert.Equal(262144, st.BlockSize);
        Assert.Equal(4, st.BlockCount);
        Assert.Empty(st.Done);
    }

    [Fact]
    public void MarkDone_is_idempotent_and_tracks_pending()
    {
        var st = DownloadState.Create(1000, 4); // 262144 min block -> 1 block
        Assert.Single(st.Pending);
        st.MarkDone(0);
        st.MarkDone(0);
        Assert.Empty(st.Pending);
        Assert.Single(st.Done);
    }

    [Fact]
    public void Save_then_Load_roundtrips()
    {
        var path = Path.Combine(_dir, "f.mp4.dlstate.json");
        var st = DownloadState.Create(600000, 16); // 3 blocks of 262144
        st.MarkDone(0);
        st.MarkDone(2);
        st.Save(path);
        var st2 = DownloadState.Load(path, 600000)!;
        Assert.Equal(new[] { 0, 2 }, st2.Done.OrderBy(x => x));
        Assert.Equal(new[] { 1 }, st2.Pending.ToArray());
    }

    [Fact]
    public void Save_is_atomic_no_tmp_left_behind()
    {
        var path = Path.Combine(_dir, "f.mp4.dlstate.json");
        var st = DownloadState.Create(600000, 16);
        st.Save(path);
        Assert.False(File.Exists(path + ".tmp"));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task Concurrent_save_from_two_threads_does_not_throw()
    {
        // 保存循环与主线程同时 Save：同一个 .tmp 被两个写者打开曾报 being used by another process
        var path = Path.Combine(_dir, "f.mp4.dlstate.json");
        var st = DownloadState.Create(600000, 16);
        var errors = new List<Exception>();
        var tasks = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 200; i++)
            {
                try { st.Save(path); }
                catch (Exception ex) { lock (errors) errors.Add(ex); }
            }
        })).ToArray();
        await Task.WhenAll(tasks);
        Assert.Empty(errors);
        Assert.False(File.Exists(path + ".tmp"));
        Assert.NotNull(DownloadState.Load(path, 600000));
    }

    [Fact]
    public void Ignores_out_of_range_done_entries()
    {
        var path = Path.Combine(_dir, "f.mp4.dlstate.json");
        File.WriteAllText(path, """{"size": 1000000, "blockSize": 262144, "done": [0, 99]}""");
        var st = DownloadState.Load(path, 1000000)!;
        Assert.Equal(new[] { 0 }, st.Done.OrderBy(x => x));
    }
}
