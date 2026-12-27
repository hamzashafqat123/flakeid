using FlakeId.Core;
using FlakeId.Leasing;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace FlakeId.Tests;

/// <summary>
/// Random schedules on virtual time: four machines with clocks of their own compete for two node numbers in a real
/// SQLite database. They crash, freeze, restart, lose answers from the store, and get paused in the middle of making
/// an ID. A failure names its seed, and the same seed always replays the same schedule.
/// Set FLAKEID_SIMULATIONS to run more of them.
/// </summary>
public class SimulationTests(ITestOutputHelper output)
{
    private static int Schedules =>
        int.TryParse(Environment.GetEnvironmentVariable("FLAKEID_SIMULATIONS"), out var given) ? given : 500;

    /// <summary>Clocks tick up to 4% too fast or slow and get set by hand. The store's clock is never set forward.</summary>
    [Fact]
    public void Ids_are_unique_and_one_live_node_holds_each_number() => Run(brokenClocks: false);

    /// <summary>
    /// Every assumption about clocks is dropped: they tick at a fifth to five times real speed, and the store's clock
    /// jumps too. Two nodes can now think they hold a number. The IDs must still be unique.
    /// </summary>
    [Fact]
    public void Ids_are_unique_even_if_every_clock_is_broken() => Run(brokenClocks: true);

    private void Run(bool brokenClocks)
    {
        var (ids, handovers, pauses, refusals) = (0L, 0L, 0L, 0L);
        for (var seed = 0; seed < Schedules; seed++)
        {
            using var simulation = new Simulation(seed, brokenClocks);
            simulation.Run(turns: 250);
            ids += simulation.Seen.Count;
            handovers += simulation.Handovers;
            pauses += simulation.Pauses;
            refusals += simulation.Refusals;
        }

        output.WriteLine($"{Schedules:N0} schedules: {ids:N0} IDs, {handovers:N0} handovers, {pauses:N0} pauses inside a call, {refusals:N0} refusals.");
        Assert.True(ids > Schedules * 50L && handovers > Schedules && pauses > Schedules, "The schedules hardly did anything.");
    }

    /// <summary>The wall clock and the monotonic clock of one machine, both derived from the simulation's time.</summary>
    private sealed class MachineClock(Simulation simulation, double rate) : TimeProvider
    {
        private readonly long _startMs = ManualClock.Noon.ToUnixTimeMilliseconds();

        public long OffsetMs { get; set; }

        public Action? PauseOnNextRead { get; set; }

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => (long)(simulation.TimeMs * rate);

        public override DateTimeOffset GetUtcNow()
        {
            if (PauseOnNextRead is { } pause)
            {
                PauseOnNextRead = null;
                pause();
            }

            return DateTimeOffset.FromUnixTimeMilliseconds(_startMs + GetTimestamp() + OffsetMs);
        }
    }

    private sealed class Machine(MachineClock clock, UnreliableStore store)
    {
        public MachineClock Clock { get; } = clock;

        public UnreliableStore Store { get; } = store;

        public FlakeNode? Node { get; set; }

        public bool Frozen { get; set; }
    }

    private sealed class Simulation : IDisposable
    {
        private static readonly FlakeLayout Layout = new(nodeBits: 8, sequenceBits: 8);
        private readonly int _seed;
        private readonly bool _brokenClocks;
        private readonly Random _random;
        private readonly SqliteConnection _keepOpen;
        private readonly SqlLeaseStore _store;
        private readonly MachineClock _storeClock;
        private readonly Machine[] _machines;
        private readonly long[] _fences = new long[2];

        public Simulation(int seed, bool brokenClocks)
        {
            (_seed, _brokenClocks, _random) = (seed, brokenClocks, new Random(seed));
            var name = $"Data Source=sim-{brokenClocks}-{seed};Mode=Memory;Cache=Shared;Pooling=False";
            _keepOpen = new SqliteConnection(name);
            _keepOpen.Open();
            _storeClock = NewClock();
            _store = new SqlLeaseStore(SqliteFactory.Instance.CreateDataSource(name), postgres: false, _storeClock);
            _store.InitializeAsync(Layout).GetAwaiter().GetResult();
            _machines = Enumerable.Range(0, 4).Select(_ => new Machine(NewClock(), new UnreliableStore(_store))).ToArray();
        }

        public double TimeMs { get; private set; } = 1;

        public HashSet<long> Seen { get; } = [];

        public int Handovers { get; private set; }

        public int Pauses { get; private set; }

        public int Refusals { get; private set; }

        public void Run(int turns)
        {
            for (var turn = 0; turn < turns; turn++)
            {
                Step(mayPause: true);
            }
        }

        public void Dispose() => _keepOpen.Dispose();

        private MachineClock NewClock() => new(
            this,
            _brokenClocks ? Math.Pow(5, (_random.NextDouble() * 2) - 1) : 0.96 + (_random.NextDouble() * 0.08))
        {
            OffsetMs = _random.Next(-30, 30),
        };

        private void Step(bool mayPause)
        {
            var machine = _machines[_random.Next(_machines.Length)];
            switch (_random.Next(100))
            {
                case < 40:
                    Issue(machine, mayPause);
                    break;
                case < 60:
                    TimeMs += _random.Next(3) == 0 ? _random.Next(1, 1500) : _random.Next(1, 20);
                    break;
                case < 82:
                    Maintain(machine);
                    break;
                case < 85:
                    machine.Frozen = !machine.Frozen;
                    break;
                case < 88:
                    machine.Node = null; // Killed. Nothing is released.
                    break;
                case < 90:
                    if (machine is { Frozen: false, Node: { } leaving })
                    {
                        machine.Store.LoseNextAnswer = _random.Next(4) == 0;
                        leaving.DisposeAsync().AsTask().GetAwaiter().GetResult();
                        machine.Store.LoseNextAnswer = false;
                        machine.Node = null;
                    }

                    break;
                case < 95:
                    machine.Clock.OffsetMs += _random.Next(4) == 0 ? _random.Next(-20_000, 20_000) : _random.Next(-60, 60);
                    break;
                case < 97:
                    machine.Clock.OffsetMs = 0; // Somebody corrects it.
                    break;
                case < 98:
                    _storeClock.OffsetMs -= _random.Next(2000);
                    break;
                default:
                    _storeClock.OffsetMs += _brokenClocks ? _random.Next(5000) : 0;
                    break;
            }
        }

        private void Issue(Machine machine, bool mayPause)
        {
            if (machine is not { Frozen: false, Node: { } node })
            {
                return;
            }

            if (mayPause && _random.Next(4) == 0)
            {
                machine.Clock.PauseOnNextRead = () =>
                {
                    Pauses++;
                    for (var i = _random.Next(1, 40); i > 0; i--)
                    {
                        Step(mayPause: false);
                    }
                };
            }

            var ids = new long[_random.Next(1, 40)];
            var count = node.TryFill(ids, out var refusal);
            machine.Clock.PauseOnNextRead = null;
            Refusals += refusal == Refusal.None ? 0 : 1;
            foreach (var id in ids.AsSpan(0, count))
            {
                Assert.True(Seen.Add(id), $"Seed {_seed}: {id} was issued twice, the second time by {Layout.Decode(id)}.");
            }
        }

        private void Maintain(Machine machine)
        {
            if (machine.Frozen)
            {
                return;
            }

            machine.Node ??= new FlakeNode(machine.Store, Layout, new FlakeNodeOptions
            {
                LeaseDuration = TimeSpan.FromSeconds(3),
                LastNode = 1,
                Generator = new GeneratorOptions { MaxWait = TimeSpan.Zero },
            }, machine.Clock);
            machine.Store.Down = _random.Next(10) == 0;
            machine.Store.LoseNextAnswer = _random.Next(10) == 0;
            try
            {
                machine.Node.MaintainAsync().GetAwaiter().GetResult();
            }
            catch (IOException)
            {
                // The node goes on with what it has.
            }

            (machine.Store.Down, machine.Store.LoseNextAnswer) = (false, false);
            if (machine.Node.Lease is { } lease && lease.Fence > _fences[lease.Node])
            {
                Handovers++;
                _fences[lease.Node] = lease.Fence;
                if (!_brokenClocks)
                {
                    AssertNobodyElseHolds(lease, machine);
                }
            }
        }

        private void AssertNobodyElseHolds(NodeLease lease, Machine holder)
        {
            foreach (var other in _machines)
            {
                if (other != holder && other.Node is { } node && node.Lease?.Node == lease.Node)
                {
                    Assert.True(
                        node.TryFill(new long[1], out _) == 0,
                        $"Seed {_seed}: node number {lease.Node} was given away while its old holder could still use it.");
                }
            }
        }
    }
}
