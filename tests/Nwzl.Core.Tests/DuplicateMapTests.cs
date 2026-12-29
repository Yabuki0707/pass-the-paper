using Nwzl.Core.Pipeline;

namespace Nwzl.Core.Tests;

public class DuplicateMapTests
{
    [Fact]
    public void Loads_primary_and_duplicates()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "duplicates.json");
        File.WriteAllText(path, """
        {"shareId":"s","groups":[
          {"hash":"AA","size":100,"primary":"p1","duplicates":["d1","d2"]},
          {"hash":"BB","size":200,"primary":"p2","duplicates":["d3"]}
        ]}
        """);

        var map = DuplicateMap.Load(path);

        Assert.Equal(3, map.Count);
        Assert.True(map.TryGetPrimary("d1", out var p1));
        Assert.Equal("p1", p1);
        Assert.True(map.TryGetPrimary("d2", out _));
        Assert.True(map.TryGetPrimary("d3", out var p2));
        Assert.Equal("p2", p2);
        Assert.False(map.TryGetPrimary("p1", out _));
    }

    [Fact]
    public void Missing_or_broken_file_yields_empty_map()
    {
        using var dir = new TempDir();
        var map = DuplicateMap.Load(Path.Combine(dir.Path, "nope.json"));
        Assert.Equal(0, map.Count);
        Assert.False(map.TryGetPrimary("x", out _));

        string bad = Path.Combine(dir.Path, "bad.json");
        File.WriteAllText(bad, "{not json");
        Assert.Equal(0, DuplicateMap.Load(bad).Count);
    }
}
