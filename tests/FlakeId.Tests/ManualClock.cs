namespace FlakeId.Tests;

/// <summary>A clock whose wall time and monotonic time only move when a test moves them, together or apart.</summary>
public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private long _wallMs = start.ToUnixTimeMilliseconds();
    private long _elapsedMs;

    public static DateTimeOffset Noon { get; } = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    public ManualClock()
        : this(Noon)
    {
    }

    /// <summary>Runs once, just before the wall clock is read. Stands for a thread that is paused at that point.</summary>
    public Action? PauseOnNextRead { get; set; }

    public long WallMs => Volatile.Read(ref _wallMs);

    public override long TimestampFrequency => 1000;

    public override long GetTimestamp() => Volatile.Read(ref _elapsedMs);

    public override DateTimeOffset GetUtcNow()
    {
        if (PauseOnNextRead is { } pause)
        {
            PauseOnNextRead = null;
            pause();
        }

        return DateTimeOffset.FromUnixTimeMilliseconds(WallMs);
    }

    /// <summary>Time passes.</summary>
    public void Advance(double milliseconds)
    {
        Interlocked.Add(ref _wallMs, (long)milliseconds);
        Interlocked.Add(ref _elapsedMs, (long)milliseconds);
    }

    /// <summary>Somebody sets the wall clock. No time passes.</summary>
    public void Step(double milliseconds) => Interlocked.Add(ref _wallMs, (long)milliseconds);
}
