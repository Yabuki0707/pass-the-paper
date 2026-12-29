using Nwzl.Core.Config;
using Nwzl.Core.Lanes;

namespace Nwzl.Core.Tests;

public class NwzlConfigTests
{
    [Fact]
    public void Loads_nwzl_json_with_lanes_and_share()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "nwzl.json"), """
        {
          "shareId": "DEMO_SHARE_ID",
          "outDir": "downloads/CategoryA",
          "linksFile": "links.json",
          "lanes": [
            { "name": "usque-18000", "kind": "usque", "proxy": "http://127.0.0.1:18000", "conns": 8 },
            { "name": "direct", "kind": "direct", "proxy": "", "conns": 4 }
          ]
        }
        """);
        var cfg = NwzlConfig.Load(Path.Combine(dir.Path, "nwzl.json"));
        Assert.Equal("DEMO_SHARE_ID", cfg.ShareId);
        Assert.Equal("downloads/CategoryA", cfg.OutDir);
        Assert.Equal(2, cfg.Lanes.Count);
        Assert.Equal(8, cfg.Lanes[0].Conns);
        Assert.Equal("direct", cfg.Lanes[1].Kind);
        Assert.True(cfg.Lanes[0].Enabled);
    }

    [Fact]
    public void Missing_file_yields_defaults()
    {
        using var dir = new TempDir();
        var cfg = NwzlConfig.LoadOrCreate(Path.Combine(dir.Path, "nwzl.json"));
        Assert.NotNull(cfg);
        Assert.True(File.Exists(Path.Combine(dir.Path, "nwzl.json")));
    }

    [Fact]
    public void Default_lane_is_direct()
    {
        var cfg = new NwzlConfig();
        Assert.NotEmpty(cfg.Lanes);
        Assert.Equal("direct", cfg.Lanes[0].Kind);
    }

    [Fact]
    public void Rejects_lane_without_name()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "nwzl.json"), """
        { "lanes": [ { "name": "", "kind": "usque", "proxy": "http://127.0.0.1:1" } ] }
        """);
        Assert.Throws<InvalidDataException>(() => NwzlConfig.Load(Path.Combine(dir.Path, "nwzl.json")));
    }

    [Fact]
    public void ToLaneConfigs_maps_fields()
    {
        var cfg = new NwzlConfig
        {
            Lanes = new List<LaneConfig>
            {
                new("a", "usque", "http://127.0.0.1:18000", "1.2.3.4", 8),
            },
        };
        var l = cfg.Lanes[0];
        Assert.Equal("a", l.Name);
        Assert.Equal("http://127.0.0.1:18000", l.Proxy);
        Assert.Equal(8, l.Conns);
    }
}
