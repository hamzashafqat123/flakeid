namespace FlakeId.Core;

/// <summary>The three values packed into an ID.</summary>
public readonly record struct FlakeParts(DateTimeOffset Time, int Node, int Sequence);

/// <summary>
/// How the 63 usable bits of an ID are shared: time on top, then node, then sequence.
/// The sign bit stays 0, so IDs are positive and sort the same way signed or unsigned.
/// Everything that shares an ID space must use the same layout. The lease store enforces that.
/// </summary>
public sealed record FlakeLayout
{
    public const int UsableBits = 63;

    /// <summary>39 bits of milliseconds is about 17 years. Less than that is almost certainly a mistake.</summary>
    public const int MinTimeBits = 39;

    /// <summary>47 bits is over 4,000 years, and still fits a <see cref="DateTimeOffset"/>.</summary>
    public const int MaxTimeBits = 47;

    public static readonly DateTimeOffset DefaultEpoch = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>41 bits of time, 10 of node, 12 of sequence.</summary>
    public static FlakeLayout Default { get; } = new();

    public FlakeLayout(int nodeBits = 10, int sequenceBits = 12, DateTimeOffset? epoch = null)
    {
        if (nodeBits is < 1 or > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(nodeBits), nodeBits, "Use 1 to 16 bits for the node number.");
        }

        if (sequenceBits is < 1 or > 20)
        {
            throw new ArgumentOutOfRangeException(nameof(sequenceBits), sequenceBits, "Use 1 to 20 bits for the sequence.");
        }

        var timeBits = UsableBits - nodeBits - sequenceBits;
        if (timeBits is < MinTimeBits or > MaxTimeBits)
        {
            throw new ArgumentException(
                $"{nodeBits} node bits and {sequenceBits} sequence bits leave {timeBits} for time. It must be {MinTimeBits} to {MaxTimeBits}.");
        }

        var start = epoch ?? DefaultEpoch;
        if (start.Year is < 1970 or > 2999 || start.UtcTicks % TimeSpan.TicksPerMillisecond != 0)
        {
            throw new ArgumentException("The epoch must be a whole millisecond between 1970 and 2999.", nameof(epoch));
        }

        NodeBits = nodeBits;
        SequenceBits = sequenceBits;
        TimeBits = timeBits;
        EpochMs = start.ToUnixTimeMilliseconds();
    }

    public int TimeBits { get; }

    public int NodeBits { get; }

    public int SequenceBits { get; }

    /// <summary>The epoch as Unix milliseconds. An ID stores milliseconds since this moment.</summary>
    public long EpochMs { get; }

    public int MaxNode => (1 << NodeBits) - 1;

    public int IdsPerMillisecond => 1 << SequenceBits;

    /// <summary>The largest number of milliseconds since the epoch that fits.</summary>
    public long MaxTick => (1L << TimeBits) - 1;

    /// <summary>The last moment that fits.</summary>
    public DateTimeOffset LastTime => DateTimeOffset.FromUnixTimeMilliseconds(EpochMs + MaxTick);

    /// <summary>
    /// Builds an ID from a node number and a position. A position is the ID without its node bits: the
    /// milliseconds since the epoch, followed by the sequence. Positions of one node are consecutive numbers.
    /// </summary>
    public long Compose(long position, int node) =>
        (position >> SequenceBits << (NodeBits + SequenceBits))
        | ((long)node << SequenceBits)
        | (position & (IdsPerMillisecond - 1L));

    public FlakeParts Decode(long id)
    {
        if (id < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(id), id, "An ID is never negative.");
        }

        return new FlakeParts(
            DateTimeOffset.FromUnixTimeMilliseconds(EpochMs + (id >> (NodeBits + SequenceBits))),
            (int)(id >> SequenceBits) & MaxNode,
            (int)(id & (IdsPerMillisecond - 1L)));
    }
}
