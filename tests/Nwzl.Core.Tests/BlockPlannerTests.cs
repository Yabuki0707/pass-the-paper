using Nwzl.Core.Download;

namespace Nwzl.Core.Tests;

public class BlockPlannerTests
{
    [Fact]
    public void BlockSize_matches_legacy_formula_when_small()
    {
        // 145 conns: target = max(145*6,16)=870; ceil(513790718/870)=590564; round up to 256KiB -> 786432 (<=4MiB, >=256KiB)
        int bs = BlockPlanner.BlockSizeFor(513790718, 145);
        Assert.Equal(786432, bs);
    }

    [Fact]
    public void BlockSize_never_below_256KiB()
    {
        Assert.Equal(262144, BlockPlanner.BlockSizeFor(1000, 8));
    }

    [Fact]
    public void BlockSize_never_above_4MiB()
    {
        Assert.Equal(4 * 1048576, BlockPlanner.BlockSizeFor(long.MaxValue / 4, 16));
    }

    [Fact]
    public void BlockSize_is_multiple_of_256KiB()
    {
        int bs = BlockPlanner.BlockSizeFor(891339472, 56);
        Assert.Equal(0, bs % 262144);
    }

    [Fact]
    public void BlockCount_rounds_up()
    {
        Assert.Equal(3, BlockPlanner.BlockCount(1000, 400));
        Assert.Equal(2, BlockPlanner.BlockCount(800, 400));
    }

    [Fact]
    public void BlockRange_clamps_last_block_to_size()
    {
        var (start, end) = BlockPlanner.BlockRange(1000, 400, 2);
        Assert.Equal(800, start);
        Assert.Equal(999, end);
    }

    [Fact]
    public void BlockRange_rejects_out_of_range_index()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BlockPlanner.BlockRange(1000, 400, 3));
    }
}
