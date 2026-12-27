using FlakeId.Leasing;

namespace FlakeId.Service;

/// <summary>Takes a node number before the server accepts requests, and gives it back after the last one.</summary>
public sealed class NodeStarter(FlakeNode node) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => node.StartAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => node.DisposeAsync().AsTask();
}
