namespace FlakeId.Core;

public sealed record GeneratorOptions
{
    /// <summary>
    /// How far, in milliseconds, IDs may run ahead of the clock. This absorbs bursts of more than one millisecond's
    /// worth of IDs and tiny backward clock steps. 0 means always wait for the next millisecond.
    /// </summary>
    public int MaxLeadMs { get; init; } = 5;

    /// <summary>A backward clock step up to this much beyond the lead is waited out. A larger one is refused at once.</summary>
    public int MaxStepBackMs { get; init; } = 50;

    /// <summary>How long one call may wait without getting an ID.</summary>
    public TimeSpan MaxWait { get; init; } = TimeSpan.FromSeconds(1);

    public void Validate()
    {
        if (MaxLeadMs is < 0 or > 1000 || MaxStepBackMs is < 0 or > 10_000)
        {
            throw new ArgumentException("MaxLeadMs must be 0 to 1000 and MaxStepBackMs 0 to 10000.");
        }

        if (MaxWait < TimeSpan.Zero || MaxWait > TimeSpan.FromMinutes(1))
        {
            throw new ArgumentException("MaxWait must be between zero and one minute.");
        }
    }
}
