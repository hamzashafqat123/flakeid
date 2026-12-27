using FlakeId.Core;
using FlakeId.Leasing;

namespace FlakeId.Tests;

/// <summary>A node, its lease and a real SQLite store, on clocks the test controls.</summary>
public sealed class FlakeNodeTests : IAsyncLifetime
{
    private static readonly FlakeLayout Layout = new(nodeBits: 8, sequenceBits: 12);
    private readonly TempFolder _folder = new();
    private readonly ManualClock _clock = new();
    private UnreliableStore _store = null!;

    public async Task InitializeAsync()
    {
        _store = new UnreliableStore(SqlLeaseStore.Sqlite(_folder.File("leases.db"), _clock));
        await _store.InitializeAsync(Layout);
    }

    public Task DisposeAsync()
    {
        _folder.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_node_paused_past_its_lease_stops_before_another_takes_its_number()
    {
        var paused = await StartNode();
        var before = paused.Next();
        var other = NewNode();

        // The other one asks for the number all the time. When it gets it, the first must already refuse.
        while (!await other.MaintainAsync())
        {
            _clock.Advance(100);
        }

        Assert.Equal(0, paused.TryFill(new long[1], out var refusal));
        Assert.Equal(Refusal.LeaseExpired, refusal);
        Assert.Equal(paused.Lease!.Node, other.Lease!.Node);
        Assert.True(other.Next() > before);
        Assert.False(await paused.MaintainAsync());
        Assert.Equal(Refusal.NoLease, Assert.Throws<FlakeRefusedException>(() => paused.Next()).Reason);
    }

    [Fact]
    public async Task A_thread_paused_in_the_middle_of_making_an_id_cannot_repeat_one()
    {
        var paused = await StartNode();
        paused.Next();
        var other = NewNode();
        var others = new long[4096 * 6];

        // The pause comes after the check of the deadline. That check can not help any more.
        _clock.PauseOnNextRead = () =>
        {
            _clock.Advance(20_000);
            Assert.True(other.MaintainAsync().GetAwaiter().GetResult());
            Assert.Equal(others.Length, other.TryFill(others, out _));
        };

        var count = paused.TryFill(new long[1], out var refusal);

        Assert.Equal((0, Refusal.ClockPastLease), (count, refusal));
    }

    [Fact]
    public async Task The_new_holder_starts_after_every_id_of_the_old_one()
    {
        var old = await StartNode();
        _clock.Advance(8_999); // The last millisecond in which it may still issue.
        var ids = new long[4096 * 6];
        old.Fill(ids);

        _clock.Advance(1_001);
        var next = await StartNode();

        Assert.True(next.Next() > ids[^1]);
        Assert.True(next.Lease!.Fence > old.Lease!.Fence);
    }

    [Fact]
    public async Task An_outage_of_the_store_is_survived_until_the_lease_runs_out()
    {
        var node = await StartNode();
        _store.Down = true;
        _clock.Advance(8_999);
        await Assert.ThrowsAsync<IOException>(() => node.MaintainAsync());
        node.Next();

        _clock.Advance(1);
        Assert.Equal(Refusal.LeaseExpired, Assert.Throws<FlakeRefusedException>(() => node.Next()).Reason);

        _store.Down = false;
        _clock.Advance(60_000);
        Assert.True(await node.MaintainAsync()); // Nobody took the number, so it goes on with the same lease.
        node.Next();
        Assert.Equal(1, node.Lease!.Fence);
    }

    [Fact]
    public async Task A_restart_with_the_clock_set_back_cannot_repeat_an_id()
    {
        var node = await StartNode();
        var before = node.Next();
        await node.DisposeAsync();

        _clock.Step(-3_600_000);
        var restarted = NewNode();
        Assert.False(await restarted.MaintainAsync());
        Assert.Equal(Refusal.NoLease, Assert.Throws<FlakeRefusedException>(() => restarted.Next()).Reason);

        _clock.Advance(3_600_001);
        Assert.True(await restarted.MaintainAsync());
        Assert.True(restarted.Next() > before);
    }

    [Fact]
    public async Task A_clean_shutdown_frees_the_number_at_once_even_after_a_burst()
    {
        var node = await StartNode();
        var ids = new long[4096 * 6]; // Runs 5 ms ahead of the clock.
        node.Fill(ids);
        await node.DisposeAsync();
        Assert.Equal(Refusal.Closed, Assert.Throws<FlakeRefusedException>(() => node.Next()).Reason);

        _clock.Advance(6);
        var next = await StartNode();
        Assert.True(next.Next() > ids[^1]);
    }

    [Fact]
    public async Task A_machine_whose_clock_is_far_ahead_or_behind_is_refused()
    {
        var ahead = new ManualClock(ManualClock.Noon.AddHours(1));
        var node = NewNode(ahead);
        await node.MaintainAsync();
        Assert.Equal(Refusal.ClockPastLease, Assert.Throws<FlakeRefusedException>(() => node.Next()).Reason);
        await node.DisposeAsync();

        _clock.Advance(1);
        var used = await StartNode();
        used.Next();
        await used.DisposeAsync();
        _clock.Advance(1);
        var late = NewNode(new ManualClock(ManualClock.Noon.AddHours(-1)));
        await late.MaintainAsync();
        Assert.Equal(Refusal.ClockMovedBack, Assert.Throws<FlakeRefusedException>(() => late.Next()).Reason);
    }

    [Fact]
    public async Task Ids_of_one_process_keep_going_up_when_its_number_changes()
    {
        var node = new FlakeNode(_store, Layout, Options with { LastNode = 1 }, _clock);
        await node.StartAsync();
        var ids = new long[4096 * 6];
        node.Fill(ids);

        // Another process gets the number while this one sleeps.
        var stolen = node.Lease!;
        _clock.Advance(10_000);
        var thief = new FlakeNode(_store, Layout, Options with { FirstNode = stolen.Node, LastNode = stolen.Node }, _clock);
        Assert.True(await thief.MaintainAsync());
        _clock.Step(-10_000);

        // The other number is free, but the store's clock is behind the last ID by now.
        Assert.True(await node.MaintainAsync());
        Assert.NotEqual(stolen.Node, node.Lease!.Node);
        _clock.Advance(1);
        Assert.True(node.Next() > ids[^1]);
        await node.DisposeAsync();
    }

    [Fact]
    public async Task The_background_loop_renews_and_a_standby_takes_over()
    {
        // The only test on the real clock. It waits for things to happen and has no opinion on how long they take.
        await using var store = SqlLeaseStore.Sqlite(_folder.File("real.db"));
        var options = Options with { LeaseDuration = TimeSpan.FromSeconds(1) };
        var active = new FlakeNode(store, Layout, options);
        await active.StartAsync();
        var firstUntil = active.Lease!.UntilMs;

        await Eventually(() => active.Lease!.UntilMs > firstUntil + 2_000);
        await using var standby = new FlakeNode(store, Layout, options);
        await standby.StartAsync();
        await active.DisposeAsync();
        await Eventually(() => standby.TryFill(new long[1], out _) == 1);
    }

    [Fact]
    public void Bad_settings_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => new FlakeNode(_store, Layout, Options with { LastNode = 256 }));
        Assert.Throws<ArgumentException>(() => new FlakeNode(_store, Layout, Options with { FirstNode = 5, LastNode = 4 }));
        Assert.Throws<ArgumentException>(() => new FlakeNode(_store, Layout, Options with { LeaseDuration = TimeSpan.Zero }));
    }

    /// <summary>Everybody competes for node number 0 on a lease of 10 seconds.</summary>
    private static FlakeNodeOptions Options => new()
    {
        LeaseDuration = TimeSpan.FromSeconds(10),
        LastNode = 0,
        Generator = new GeneratorOptions { MaxWait = TimeSpan.Zero },
    };

    private FlakeNode NewNode(ManualClock? clock = null) => new(_store, Layout, Options, clock ?? _clock);

    private async Task<FlakeNode> StartNode()
    {
        var node = NewNode();
        Assert.True(await node.MaintainAsync());
        return node;
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var waited = 0; !condition(); waited += 20)
        {
            Assert.True(waited < 60_000, "This did not happen within a minute.");
            await Task.Delay(20);
        }
    }
}
