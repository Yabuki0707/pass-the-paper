using Nwzl.Core.Pipeline;

namespace Nwzl.Core.Tests;

public class RenameMapTests
{
    [Fact]
    public void Loads_entries_and_resolves_by_folder()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "rename-log.json"), """
        {"root":"C:/demo","entries":[
          {"at":1,"key":"k1","old":"CategoryA/clip_a.mp4","new":"CategoryA/CategoryA Ep01 TitleA.mp4"},
          {"at":1,"key":"k2","old":"CategoryB/clip_b.mp4","new":"CategoryB/CategoryB Ep01 TitleB.mp4"}
        ]}
        """);
        var map = RenameMap.Load(Path.Combine(dir.Path, "rename-log.json"));
        Assert.Equal(2, map.Count);
        Assert.Equal("CategoryA Ep01 TitleA.mp4", map.Resolve("CategoryA", "clip_a.mp4"));
        Assert.Equal("CategoryB Ep01 TitleB.mp4", map.Resolve("CategoryB", "clip_b.mp4"));
        Assert.Null(map.Resolve("CategoryA", "clip_b.mp4"));
        Assert.Null(map.Resolve("unknown", "clip_a.mp4"));
    }

    [Fact]
    public void Missing_or_corrupt_file_yields_empty_map()
    {
        var map = RenameMap.Load("does-not-exist.json");
        Assert.Equal(0, map.Count);
        Assert.Null(map.Resolve("a", "b"));

        using var dir = new TempDir();
        var bad = Path.Combine(dir.Path, "bad.json");
        File.WriteAllText(bad, "{not json");
        Assert.Equal(0, RenameMap.Load(bad).Count);
    }
}
