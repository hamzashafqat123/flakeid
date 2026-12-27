using FlakeId.Core;
using FlakeId.Leasing;

namespace FlakeId.Tests;

/// <summary>The rules every lease store must follow. Run against both databases.</summary>
public abstract class LeaseStoreTests : IAsyncLifetime
{
    protected static readonly FlakeLayout Layout = new(nodeBits: 8, sequenceBits: 12);
    private static readonly TimeSpan TenSeconds = TimeSpan.FromSeconds(10);

    protected ManualClock Clock { get; } = new();

    private SqlLeaseStore Store { get; set; } = null!;

    protected abstract SqlLeaseStore Open();

    public virtual async Task InitializeAsync()
    {
        Store = Open();
        await Store.InitializeAsync(Layout);
    }

    public virtual async Task DisposeAsync() => await Store.DisposeAsync();

    [Fact]
    public async Task Many_processes_starting_together_get_different_numbers()
    {
        var stores = Enumerable.Range(0, 8).Select(_ => Open()).ToList();

        var leases = await Task.WhenAll(stores.Select(store => Task.Run(async () =>
        {
            await store.InitializeAsync(Layout); // Creating the tables at the same time must work too.
            var taken = new List<NodeLease>();
            for (var i = 0; i < 6; i++)
            {
                taken.Add(Assert.IsType<NodeLease>(await store.AcquireAsync("p", 0, Layout.MaxNode, TenSeconds)));
            }

            return taken;
        })));

        Assert.Equal(48, leases.SelectMany(l => l).Select(l => l.Node).Distinct().Count());
        foreach (var store in stores)
        {
            await store.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_number_is_taken_again_only_after_it_expires_and_from_where_it_ended()
    {
        var first = (await Store.AcquireAsync("a", 3, 3, TenSeconds))!;
        Assert.Equal((3, Clock.WallMs + 10_000), (first.Node, first.UntilMs));

        Clock.Advance(9_999);
        Assert.Null(await Store.AcquireAsync("b", 3, 3, TenSeconds));

        Clock.Advance(1);
        var second = (await Store.AcquireAsync("b", 3, 3, TenSeconds))!;
        Assert.Equal((first.Fence + 1, first.UntilMs), (second.Fence, second.FromMs));
    }

    [Fact]
    public async Task Only_the_current_holder_can_renew_or_release()
    {
        var old = (await Store.AcquireAsync("a", 3, 3, TenSeconds))!;
        Clock.Advance(10_000);

        // Expired, but nobody else had the number in the meantime.
        var until = await Store.RenewAsync(old, TenSeconds);
        Assert.Equal(Clock.WallMs + 10_000, until);

        Clock.Advance(10_000);
        var current = (await Store.AcquireAsync("b", 3, 3, TenSeconds))!;
        Assert.Null(await Store.RenewAsync(old, TenSeconds));
        await Store.ReleaseAsync(old, old.FromMs);
        Assert.Null(await Store.AcquireAsync("c", 3, 3, TenSeconds));
        Assert.NotNull(await Store.RenewAsync(current, TenSeconds));
    }

    [Fact]
    public async Task A_released_number_is_free_at_once_and_can_not_be_renewed()
    {
        var lease = (await Store.AcquireAsync("a", 3, 3, TenSeconds))!;
        await Store.ReleaseAsync(lease, Clock.WallMs + 2);

        Assert.Null(await Store.RenewAsync(lease, TenSeconds));
        Assert.Null(await Store.AcquireAsync("b", 3, 3, TenSeconds));
        Clock.Advance(2);
        Assert.Equal(Clock.WallMs, (await Store.AcquireAsync("b", 3, 3, TenSeconds))!.FromMs);
    }

    [Fact]
    public async Task A_release_can_not_move_the_mark_outside_the_lease()
    {
        await Store.ReleaseAsync((await Store.AcquireAsync("a", 3, 3, TenSeconds))!, Clock.WallMs);
        var lease = (await Store.AcquireAsync("a", 3, 3, TenSeconds))!;

        await Store.ReleaseAsync(lease, lease.FromMs - 1);
        await Store.ReleaseAsync(lease, lease.UntilMs + 1);

        Assert.Equal(lease.UntilMs, await Store.RenewAsync(lease, TenSeconds)); // Still held.
    }

    [Fact]
    public async Task A_clock_that_is_set_back_never_lowers_a_mark()
    {
        var lease = (await Store.AcquireAsync("a", 3, 3, TenSeconds))!;

        Clock.Step(-3_600_000);

        Assert.Equal(lease.UntilMs, await Store.RenewAsync(lease, TenSeconds));
        Assert.Null(await Store.AcquireAsync("b", 3, 3, TenSeconds));
        Assert.Equal(4, (await Store.AcquireAsync("b", 3, 4, TenSeconds))!.Node); // A number without a mark is fine.
    }

    [Fact]
    public async Task A_store_belongs_to_one_layout()
    {
        await using var other = Open();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => other.InitializeAsync(new FlakeLayout(10, 12)));

        Assert.Contains("8 node bits", error.Message);
    }

    [Fact]
    public async Task Marks_survive_closing_and_opening_the_store()
    {
        var lease = (await Store.AcquireAsync("a", 3, 3, TenSeconds))!;
        await using var reopened = Open();
        await reopened.InitializeAsync(Layout);

        Assert.Null(await reopened.AcquireAsync("b", 3, 3, TenSeconds));
        Clock.Advance(10_000);
        Assert.Equal(lease.UntilMs, (await reopened.AcquireAsync("b", 3, 3, TenSeconds))!.FromMs);
    }
}

public sealed class SqliteLeaseStoreTests : LeaseStoreTests
{
    private readonly TempFolder _folder = new();

    protected override SqlLeaseStore Open() => SqlLeaseStore.Sqlite(_folder.File("leases.db"), Clock);

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        _folder.Dispose();
    }
}

[Collection(PostgresCollection.Name)]
public sealed class PostgresLeaseStoreTests(PostgresServer server) : LeaseStoreTests
{
    private string _database = "";

    public override async Task InitializeAsync()
    {
        _database = await server.CreateDatabaseAsync();
        await base.InitializeAsync();
    }

    protected override SqlLeaseStore Open() => SqlLeaseStore.Postgres(_database, Clock);

    [Fact]
    public async Task Without_a_test_clock_the_time_comes_from_the_server()
    {
        await using var store = SqlLeaseStore.Postgres(_database);

        var before = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeMilliseconds();
        var lease = (await store.AcquireAsync("a", 3, 3, TimeSpan.FromSeconds(10)))!;

        // Only a sanity check of the unit: the server may be another machine with a clock of its own.
        Assert.InRange(lease.UntilMs, before, before + 1_200_000);
        Assert.True(await store.RenewAsync(lease, TimeSpan.FromSeconds(20)) > lease.UntilMs);
    }
}
