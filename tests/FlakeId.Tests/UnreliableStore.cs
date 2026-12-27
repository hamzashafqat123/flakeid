using FlakeId.Core;
using FlakeId.Leasing;

namespace FlakeId.Tests;

/// <summary>A real store behind a bad connection: requests can fail, and so can the answers to requests that worked.</summary>
public sealed class UnreliableStore(ILeaseStore store) : ILeaseStore
{
    public bool Down { get; set; }

    public bool LoseNextAnswer { get; set; }

    public Task InitializeAsync(FlakeLayout layout, CancellationToken cancel = default) => store.InitializeAsync(layout, cancel);

    public Task<NodeLease?> AcquireAsync(string owner, int firstNode, int lastNode, TimeSpan duration, CancellationToken cancel = default) =>
        Send(() => store.AcquireAsync(owner, firstNode, lastNode, duration, cancel));

    public Task<long?> RenewAsync(NodeLease lease, TimeSpan duration, CancellationToken cancel = default) =>
        Send(() => store.RenewAsync(lease, duration, cancel));

    public Task ReleaseAsync(NodeLease lease, long nextUnusedMs, CancellationToken cancel = default) =>
        Send(async () =>
        {
            await store.ReleaseAsync(lease, nextUnusedMs, cancel);
            return true;
        });

    private async Task<T> Send<T>(Func<Task<T>> request)
    {
        if (Down)
        {
            throw new IOException("The store is down.");
        }

        var answer = await request();
        if (LoseNextAnswer)
        {
            LoseNextAnswer = false;
            throw new IOException("The answer was lost.");
        }

        return answer;
    }
}
