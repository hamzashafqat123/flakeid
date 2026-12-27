using FlakeId.Core;

namespace FlakeId.Tests;

public class LayoutTests
{
    [Fact]
    public void Default_layout_is_41_10_12_and_lasts_69_years()
    {
        var layout = FlakeLayout.Default;

        Assert.Equal((41, 10, 12), (layout.TimeBits, layout.NodeBits, layout.SequenceBits));
        Assert.Equal((1023, 4096), (layout.MaxNode, layout.IdsPerMillisecond));
        Assert.Equal(2094, layout.LastTime.Year);
    }

    [Fact]
    public void Bits_are_where_the_layout_says()
    {
        // 1 ms after the epoch, node 2, sequence 3.
        var id = FlakeLayout.Default.Compose((1L << 12) | 3, node: 2);

        Assert.Equal((1L << 22) + (2L << 12) + 3, id);
        Assert.Equal(new FlakeParts(FlakeLayout.DefaultEpoch.AddMilliseconds(1), 2, 3), FlakeLayout.Default.Decode(id));
    }

    [Theory]
    [InlineData(10, 12)]
    [InlineData(16, 8)]
    [InlineData(4, 20)]
    [InlineData(8, 8)]
    public void Decode_undoes_compose_and_later_times_give_larger_ids(int nodeBits, int sequenceBits)
    {
        var layout = new FlakeLayout(nodeBits, sequenceBits);
        var random = new Random(7);
        for (var i = 0; i < 5_000; i++)
        {
            var tick = random.NextInt64(layout.MaxTick);
            var (node, sequence) = (random.Next(layout.MaxNode + 1), random.Next(layout.IdsPerMillisecond));

            var id = layout.Compose((tick << sequenceBits) | (long)sequence, node);

            Assert.Equal(
                new FlakeParts(DateTimeOffset.FromUnixTimeMilliseconds(layout.EpochMs + tick), node, sequence),
                layout.Decode(id));
            Assert.True(layout.Compose((tick + 1) << sequenceBits, 0) > id);
        }
    }

    [Fact]
    public void Largest_id_is_the_largest_positive_long()
    {
        var layout = FlakeLayout.Default;

        var last = layout.Compose((layout.MaxTick << 12) | 4095, layout.MaxNode);

        Assert.Equal(long.MaxValue, last);
        Assert.Equal(new FlakeParts(layout.LastTime, 1023, 4095), layout.Decode(last));
        Assert.Throws<ArgumentOutOfRangeException>(() => layout.Decode(-1));
    }

    [Theory]
    [InlineData(0, 12)] // no node bits
    [InlineData(17, 4)] // too many node bits
    [InlineData(10, 0)] // no sequence bits
    [InlineData(2, 21)] // too many sequence bits
    [InlineData(13, 12)] // 38 bits of time, under 9 years
    [InlineData(5, 10)] // 48 bits of time, past the year 9999
    public void Unusable_layouts_are_rejected(int nodeBits, int sequenceBits) =>
        Assert.ThrowsAny<ArgumentException>(() => new FlakeLayout(nodeBits, sequenceBits));

    [Fact]
    public void Unusable_epochs_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => new FlakeLayout(epoch: DateTimeOffset.UnixEpoch.AddDays(-1)));
        Assert.Throws<ArgumentException>(() => new FlakeLayout(epoch: FlakeLayout.DefaultEpoch.AddTicks(1)));
    }
}
