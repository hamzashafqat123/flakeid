namespace FlakeId.Core;

/// <summary>
/// Hands out IDs for one node number, from any number of threads, without a lock.
///
/// All mutable state is one 64-bit number: the next free position. A position is (milliseconds since the epoch,
/// sequence) packed together, so positions are plain consecutive integers and "next millisecond, sequence 0" is
/// simply "plus one". The layout leaves at least one bit for the node, so the top bit of the state is free. It
/// means "closed".
///
/// Why no ID is repeated: the state changes only by compare-and-swap, and every swap moves it up. A swap from s to e
/// succeeds for exactly one thread, and that thread owns every position it skipped over or claimed below e. Nobody
/// can claim below e again. Because the state never returns to an old value, there is no ABA problem.
/// The clock is only a hint for where to continue. It can make the generator skip or wait, never go back.
/// </summary>
public sealed class FlakeGenerator
{
    private const long ClosedBit = long.MinValue;

    private readonly TimeProvider _clock;
    private readonly GeneratorOptions _options;

    private long _state;    // next free position, or that with ClosedBit set
    private long _endTick;  // IDs must stay below this millisecond. Only ever grows.
    private long _deadline; // monotonic time after which nothing is issued. Only ever grows.

    /// <param name="fromMs">Unix milliseconds. IDs below this may belong to an earlier user of the node number.</param>
    /// <param name="untilMs">Unix milliseconds. IDs from here on may belong to a later user of the node number.</param>
    /// <param name="deadline">A <see cref="TimeProvider.GetTimestamp"/> value after which nothing is issued.</param>
    public FlakeGenerator(
        FlakeLayout layout,
        int node,
        GeneratorOptions? options = null,
        TimeProvider? clock = null,
        long fromMs = 0,
        long untilMs = long.MaxValue,
        long deadline = long.MaxValue)
    {
        if (node < 0 || node > layout.MaxNode)
        {
            throw new ArgumentOutOfRangeException(nameof(node), node, $"The node number must be 0 to {layout.MaxNode}.");
        }

        Layout = layout;
        Node = node;
        _options = options ?? new GeneratorOptions();
        _options.Validate();
        _clock = clock ?? TimeProvider.System;
        _state = Math.Clamp(fromMs - layout.EpochMs, 0, layout.MaxTick + 1) << layout.SequenceBits;
        _endTick = EndTick(untilMs);
        _deadline = deadline;
    }

    public FlakeLayout Layout { get; }

    public int Node { get; }

    /// <summary>How far the next ID is ahead of the clock, in milliseconds. Negative when the generator is idle.</summary>
    public long LeadMs => ((Volatile.Read(ref _state) & ~ClosedBit) >> Layout.SequenceBits) - ReadTick();

    public long Next()
    {
        Span<long> one = stackalloc long[1];
        Fill(one);
        return one[0];
    }

    /// <summary>Fills the whole span or throws. IDs taken before a refusal are skipped, never reused.</summary>
    public void Fill(Span<long> ids)
    {
        if (TryFill(ids, out var refusal) < ids.Length)
        {
            throw new FlakeRefusedException(refusal, FlakeRefusedException.Describe(refusal));
        }
    }

    /// <summary>
    /// Fills as much of the span as it can and returns how many IDs that was. They are in ascending order. If it is
    /// not the whole span, <paramref name="refusal"/> says why.
    /// </summary>
    public int TryFill(Span<long> ids, out Refusal refusal)
    {
        refusal = Refusal.None;
        var filled = 0;
        var waitingSince = -1L;
        var spinner = new SpinWait();
        while (filled < ids.Length)
        {
            var count = Claim(ids.Length - filled, out var position, out refusal, out var stepBackMs);
            if (count > 0)
            {
                for (var i = 0; i < count; i++)
                {
                    ids[filled++] = Layout.Compose(position + i, Node);
                }

                waitingSince = -1;
                continue;
            }

            if (refusal != Refusal.Busy || _options.MaxWait == TimeSpan.Zero)
            {
                return filled;
            }

            if (waitingSince < 0)
            {
                waitingSince = _clock.GetTimestamp();
            }
            else if (_clock.GetElapsedTime(waitingSince) >= _options.MaxWait)
            {
                return filled;
            }

            if (stepBackMs > 1)
            {
                Thread.Sleep(1);
            }
            else
            {
                spinner.SpinOnce(sleep1Threshold: -1); // The next millisecond is close, and Sleep(1) can take 15 ms.
            }
        }

        return filled;
    }

    /// <summary>Lets the generator go on for longer, after its lease was renewed. Never shortens anything.</summary>
    public void Extend(long untilMs, long deadline)
    {
        // Plain "larger wins" is enough: only the lease keeper calls this, and a thread that still sees
        // the old, smaller value merely refuses a little early.
        Volatile.Write(ref _endTick, Math.Max(Volatile.Read(ref _endTick), EndTick(untilMs)));
        Volatile.Write(ref _deadline, Math.Max(Volatile.Read(ref _deadline), deadline));
    }

    /// <summary>
    /// Stops the generator for good and returns the first Unix millisecond it has not touched. Setting the bit makes
    /// every compare-and-swap in progress fail, so no ID can appear at or after the returned time.
    /// </summary>
    public long Close()
    {
        var next = Interlocked.Or(ref _state, ClosedBit) & ~ClosedBit;
        return Layout.EpochMs + ((next + Layout.IdsPerMillisecond - 1) >> Layout.SequenceBits);
    }

    /// <summary>Claims up to <paramref name="wanted"/> consecutive positions with one compare-and-swap.</summary>
    private int Claim(int wanted, out long first, out Refusal refusal, out long stepBackMs)
    {
        first = 0;
        stepBackMs = 0;
        while (true)
        {
            // The state is read before the clock. The other way round, a thread that was paused between the two
            // would compare an old time with a new state and report a backward step that never happened.
            var state = Volatile.Read(ref _state);
            if (state < 0)
            {
                refusal = Refusal.Closed;
                return 0;
            }

            if (_clock.GetTimestamp() >= Volatile.Read(ref _deadline))
            {
                refusal = Refusal.LeaseExpired;
                return 0;
            }

            var now = ReadTick();
            if (now < 0 || now > Layout.MaxTick)
            {
                refusal = Refusal.ClockOutOfRange;
                return 0;
            }

            var leadLimit = now + _options.MaxLeadMs + 1;
            var leaseLimit = Volatile.Read(ref _endTick);
            var end = Math.Min(leadLimit, leaseLimit) << Layout.SequenceBits;
            var expected = state;
            while (Math.Max(expected, now << Layout.SequenceBits) is var start && start < end)
            {
                var count = (int)Math.Min(wanted, end - start);
                var found = Interlocked.CompareExchange(ref _state, start + count, expected);
                if (found == expected)
                {
                    first = start;
                    refusal = Refusal.None;
                    return count;
                }

                if (found < 0)
                {
                    refusal = Refusal.Closed;
                    return 0;
                }

                // Another thread was faster. Try again from what it left, with the same clock reading: that keeps the
                // time between two attempts, in which a third thread can interfere, down to a few nanoseconds.
                expected = found;
            }

            if (expected != state)
            {
                continue; // Others used up all that this clock reading allows. Only a new one can justify a refusal.
            }

            // Zero or less in normal operation: the state never passes the lead limit unless the clock goes back.
            stepBackMs = (state >> Layout.SequenceBits) - leadLimit;
            refusal = stepBackMs > _options.MaxStepBackMs ? Refusal.ClockMovedBack
                : Math.Max(state, now << Layout.SequenceBits) >= leaseLimit << Layout.SequenceBits ? Refusal.ClockPastLease
                : Refusal.Busy;
            return 0;
        }
    }

    private long ReadTick() => _clock.GetUtcNow().ToUnixTimeMilliseconds() - Layout.EpochMs;

    private long EndTick(long untilMs) => Math.Clamp(untilMs - Layout.EpochMs, 0, Layout.MaxTick + 1);
}
