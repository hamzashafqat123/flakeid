using FlakeId.Core;

namespace FlakeId.Leasing;

public sealed record FlakeNodeOptions
{
    /// <summary>A name for people who look into the lease store. It decides nothing.</summary>
    public string Owner { get; init; } = $"{Environment.MachineName}/{Environment.ProcessId}";

    /// <summary>
    /// How long a node number stays reserved without renewal. IDs keep coming for nearly this long when the lease
    /// store is down, and a crashed process keeps its number busy for this long.
    /// </summary>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>First node number this process may take. Lets data centres with separate stores use separate ranges.</summary>
    public int FirstNode { get; init; }

    /// <summary>Last node number this process may take. Null means the largest the layout allows.</summary>
    public int? LastNode { get; init; }

    public GeneratorOptions Generator { get; init; } = new();

    /// <summary>The node stops this much before the store lets the number go. Covers clocks that tick at different speeds.</summary>
    public TimeSpan SafetyMargin => LeaseDuration / 10;

    public void Validate(FlakeLayout layout)
    {
        Generator.Validate();
        if (LeaseDuration < TimeSpan.FromSeconds(1) || LeaseDuration > TimeSpan.FromHours(1))
        {
            throw new ArgumentException("LeaseDuration must be between one second and one hour.");
        }

        if (FirstNode < 0 || FirstNode > (LastNode ?? layout.MaxNode) || LastNode > layout.MaxNode)
        {
            throw new ArgumentException($"FirstNode and LastNode must be a range within 0 to {layout.MaxNode}.");
        }
    }
}
