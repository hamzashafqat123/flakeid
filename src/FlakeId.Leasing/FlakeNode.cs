using FlakeId.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlakeId.Leasing;

/// <summary>
/// An ID generator that leases its node number, keeps the lease alive, and stops when it cannot.
/// Each lease gets its own <see cref="FlakeGenerator"/>, so a thread that was paused while the number changed can
/// never combine the new number with the old state.
/// </summary>
public sealed class FlakeNode : IAsyncDisposable
{
    private readonly ILeaseStore _store;
    private readonly FlakeNodeOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lazy<Task> _stop;

    private volatile Holding? _holding;
    private long _floorMs; // IDs of this process never go below this, also after a change of number
    private bool _waiting;
    private Task _keeper = Task.CompletedTask;

    public FlakeNode(
        ILeaseStore store,
        FlakeLayout? layout = null,
        FlakeNodeOptions? options = null,
        TimeProvider? clock = null,
        ILogger<FlakeNode>? log = null)
    {
        _store = store;
        Layout = layout ?? FlakeLayout.Default;
        _options = options ?? new FlakeNodeOptions();
        _options.Validate(Layout);
        _clock = clock ?? TimeProvider.System;
        _log = log ?? NullLogger<FlakeNode>.Instance;
        _stop = new Lazy<Task>(StopAsync);
    }

    public FlakeLayout Layout { get; }

    /// <summary>The lease as last confirmed by the store, or null while no number is held.</summary>
    public NodeLease? Lease => _holding?.Lease;

    /// <summary>
    /// Prepares the store, tries to get a node number and starts renewing in the background. Throws if the store
    /// cannot be reached or was made for another layout. If all numbers are taken it returns normally and keeps trying.
    /// </summary>
    public async Task StartAsync(CancellationToken cancel = default)
    {
        await _store.InitializeAsync(Layout, cancel);
        await MaintainAsync(cancel);
        _keeper = Task.Run(KeepLeaseAsync, CancellationToken.None);
    }

    public long Next()
    {
        Span<long> one = stackalloc long[1];
        Fill(one);
        return one[0];
    }

    /// <summary>Fills the whole span or throws <see cref="FlakeRefusedException"/>.</summary>
    public void Fill(Span<long> ids)
    {
        if (TryFill(ids, out var refusal) < ids.Length)
        {
            throw new FlakeRefusedException(refusal, FlakeRefusedException.Describe(refusal));
        }
    }

    /// <summary>Fills as much of the span as it can. See <see cref="FlakeGenerator.TryFill"/>.</summary>
    public int TryFill(Span<long> ids, out Refusal refusal)
    {
        var filled = 0;
        FlakeGenerator? previous = null;
        while (true)
        {
            var generator = _holding?.Generator;
            if (generator is null || generator == previous)
            {
                refusal = generator is null ? Refusal.NoLease : Refusal.Closed;
                return filled;
            }

            filled += generator.TryFill(ids[filled..], out refusal);
            if (refusal != Refusal.Closed)
            {
                return filled;
            }

            previous = generator; // The number was swapped in the meantime. Go on with the new one.
        }
    }

    /// <summary>
    /// One round of lease keeping: renew, or take a new number if this one is lost or there is none. Returns whether a
    /// number is held afterwards. <see cref="StartAsync"/> calls this on a timer. Never run two at once.
    /// </summary>
    public async Task<bool> MaintainAsync(CancellationToken cancel = default)
    {
        if (_holding is { } held)
        {
            var asked = _clock.GetTimestamp();
            if (await _store.RenewAsync(held.Lease, _options.LeaseDuration, cancel) is { } until)
            {
                held.Generator.Extend(until, Deadline(asked));
                _holding = held with { Lease = held.Lease with { UntilMs = until } };
                return true;
            }

            _log.LogWarning("Lost node number {Node} (fence {Fence}).", held.Lease.Node, held.Lease.Fence);
            _holding = null;
            _floorMs = held.Generator.Close();
        }

        var start = _clock.GetTimestamp();
        var lease = await _store.AcquireAsync(
            _options.Owner, _options.FirstNode, _options.LastNode ?? Layout.MaxNode, _options.LeaseDuration, cancel);
        if (lease is null)
        {
            if (!_waiting)
            {
                _log.LogWarning("No node number is free. All are leased, or were used at a later time than the store's clock shows.");
            }

            _waiting = true;
            return false;
        }

        var generator = new FlakeGenerator(
            Layout, lease.Node, _options.Generator, _clock, Math.Max(lease.FromMs, _floorMs), lease.UntilMs, Deadline(start));
        _holding = new Holding(lease, generator);
        _waiting = false;
        _log.LogInformation("Holding node number {Node} (fence {Fence}).", lease.Node, lease.Fence);
        return true;
    }

    /// <summary>Stops issuing, then gives the node number back so that it can be used again at once. Every caller waits for the end.</summary>
    public ValueTask DisposeAsync() => new(_stop.Value);

    private async Task StopAsync()
    {
        await _stopping.CancelAsync();
        await _keeper;
        _stopping.Dispose();
        if (_holding is { } held)
        {
            var nextUnused = held.Generator.Close();
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _store.ReleaseAsync(held.Lease, nextUnused, limit.Token);
            }
            catch (Exception error)
            {
                _log.LogWarning(error, "Could not release node number {Node}. It will expire.", held.Lease.Node);
            }
        }
    }

    // Counted from before the request was sent. The store starts counting later, so it always lets go later.
    private long Deadline(long asked) =>
        asked + (long)((_options.LeaseDuration - _options.SafetyMargin).TotalSeconds * _clock.TimestampFrequency);

    private async Task KeepLeaseAsync()
    {
        var healthy = _holding is not null;
        while (true)
        {
            // Renew at a third of the lease, so two attempts can fail without consequences. Retry sooner after a failure.
            var pause = _options.LeaseDuration / (healthy ? 3 : 15);
            try
            {
                await Task.Delay(pause, _clock, _stopping.Token);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
                limit.CancelAfter(_options.LeaseDuration / 3);
                healthy = await MaintainAsync(limit.Token);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                healthy = false;
                _log.LogWarning(error, "The lease store did not answer. IDs continue until the current lease runs out.");
            }
        }
    }

    private sealed record Holding(NodeLease Lease, FlakeGenerator Generator);
}
