using FlakeId.Core;

namespace FlakeId.Leasing;

/// <summary>
/// The right to make IDs with one node number for one range of ID times.
/// </summary>
/// <param name="Fence">Goes up every time the number changes hands. Only the current value can renew or release.</param>
/// <param name="FromMs">Unix milliseconds. Earlier ID times belong to earlier holders.</param>
/// <param name="UntilMs">Unix milliseconds. ID times from here on may go to the next holder.</param>
public sealed record NodeLease(int Node, long Fence, long FromMs, long UntilMs);

/// <summary>
/// Remembers who may use which node number. For each number it keeps one time, "free at", with two meanings: before
/// it nobody else may take the number, and every ID made so far with that number has an earlier time. The next
/// holder starts there. So two holders of one number can never make the same ID, whatever their clocks do.
/// Only a release by the current holder can lower it, and never below the IDs that holder has made.
/// </summary>
public interface ILeaseStore
{
    /// <summary>Creates the tables if needed. Fails if they were made for a different layout.</summary>
    Task InitializeAsync(FlakeLayout layout, CancellationToken cancel = default);

    /// <summary>Takes a free number between the two given, or returns null if there is none.</summary>
    Task<NodeLease?> AcquireAsync(string owner, int firstNode, int lastNode, TimeSpan duration, CancellationToken cancel = default);

    /// <summary>Returns the new end of the lease, or null if the number has changed hands.</summary>
    Task<long?> RenewAsync(NodeLease lease, TimeSpan duration, CancellationToken cancel = default);

    /// <summary>Gives the number back early. <paramref name="nextUnusedMs"/> is the first ID time never used.</summary>
    Task ReleaseAsync(NodeLease lease, long nextUnusedMs, CancellationToken cancel = default);
}
