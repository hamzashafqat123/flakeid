using FlakeId.Core;

namespace FlakeId.Bench;

/// <summary>The same rules as <see cref="FlakeGenerator"/> with separate fields and a lock. Only for comparison.</summary>
public sealed class LockedGenerator(FlakeLayout layout, int node, TimeProvider clock)
{
    private const int MaxLeadMs = 5;
    private readonly object _lock = new();
    private readonly long _deadline = long.MaxValue;
    private long _tick;
    private int _sequence;

    public long Next()
    {
        while (true)
        {
            lock (_lock)
            {
                if (clock.GetTimestamp() >= _deadline)
                {
                    throw new FlakeRefusedException(Refusal.LeaseExpired, "The lease ran out.");
                }

                var now = clock.GetUtcNow().ToUnixTimeMilliseconds() - layout.EpochMs;
                var (tick, sequence) = now > _tick ? (now, 0) : (_tick, _sequence + 1);
                if (sequence == layout.IdsPerMillisecond)
                {
                    (tick, sequence) = (tick + 1, 0);
                }

                if (tick <= now + MaxLeadMs)
                {
                    (_tick, _sequence) = (tick, sequence);
                    return layout.Compose((tick << layout.SequenceBits) | (long)sequence, node);
                }
            }

            Thread.Yield();
        }
    }
}
