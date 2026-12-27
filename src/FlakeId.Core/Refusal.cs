namespace FlakeId.Core;

/// <summary>Why no ID was handed out.</summary>
public enum Refusal
{
    None,

    /// <summary>All IDs up to the lead limit are used and the clock did not move on within <see cref="GeneratorOptions.MaxWait"/>.</summary>
    Busy,

    /// <summary>The clock is too far behind the last ID.</summary>
    ClockMovedBack,

    /// <summary>The clock is past the last moment this lease covers. It jumped ahead, or the lease was not renewed.</summary>
    ClockPastLease,

    /// <summary>The clock is before the epoch, or past the last moment the layout can hold.</summary>
    ClockOutOfRange,

    /// <summary>The lease on the node number ran out and has not been renewed.</summary>
    LeaseExpired,

    /// <summary>No node number is held at the moment.</summary>
    NoLease,

    /// <summary>This generator was shut down for good.</summary>
    Closed,
}

public sealed class FlakeRefusedException(Refusal reason, string message) : InvalidOperationException(message)
{
    public Refusal Reason { get; } = reason;

    public static string Describe(Refusal reason) => reason switch
    {
        Refusal.Busy => "IDs are being requested faster than the layout allows.",
        Refusal.ClockMovedBack => "The clock is too far behind the last ID. IDs are refused until it catches up, so that none is repeated.",
        Refusal.ClockPastLease => "The clock is past the end of the lease on this node number. It jumped ahead, or the lease was not renewed.",
        Refusal.ClockOutOfRange => "The clock is outside the time range the layout can hold.",
        Refusal.LeaseExpired => "The lease on this node number ran out and could not be renewed.",
        Refusal.NoLease => "No node number is held at the moment. All may be in use, or the clock may be behind the marks in the lease store.",
        Refusal.Closed => "This generator has been shut down.",
        _ => "No ID was refused.",
    };
}
