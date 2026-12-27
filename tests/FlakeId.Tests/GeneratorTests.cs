using FlakeId.Core;

namespace FlakeId.Tests;

/// <summary>One thread and a clock that stands still unless the test moves it.</summary>
public class GeneratorTests
{
    private static readonly FlakeLayout Layout = FlakeLayout.Default;
    private readonly ManualClock _clock = new();

    // Refuse at once instead of waiting, because nobody moves the clock while a call waits.
    private static readonly GeneratorOptions NoWait = new() { MaxLeadMs = 5, MaxStepBackMs = 50, MaxWait = TimeSpan.Zero };

    [Fact]
    public void An_id_holds_the_time_the_node_and_a_sequence()
    {
        var generator = new FlakeGenerator(Layout, 42, NoWait, _clock);

        Assert.Equal(new FlakeParts(ManualClock.Noon, 42, 0), Layout.Decode(generator.Next()));
        Assert.Equal(new FlakeParts(ManualClock.Noon, 42, 1), Layout.Decode(generator.Next()));
        _clock.Advance(1);
        Assert.Equal(new FlakeParts(ManualClock.Noon.AddMilliseconds(1), 42, 0), Layout.Decode(generator.Next()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void A_burst_borrows_from_the_next_milliseconds_up_to_the_lead_and_no_further(int lead)
    {
        var generator = new FlakeGenerator(Layout, 1, NoWait with { MaxLeadMs = lead }, _clock);
        var ids = new long[100_000];

        var count = generator.TryFill(ids, out var refusal);

        Assert.Equal((1 + lead) * 4096, count);
        Assert.Equal(Refusal.Busy, refusal);
        Assert.Equal(ManualClock.Noon.AddMilliseconds(lead), Layout.Decode(ids[count - 1]).Time);
        AssertAscending(ids.AsSpan(0, count));

        // Every millisecond that passes gives room for 4,096 more.
        _clock.Advance(1);
        Assert.Equal(4096, generator.TryFill(ids, out _));
    }

    [Fact]
    public void Waiting_ends_when_the_clock_moves_on_and_gives_up_when_it_does_not()
    {
        var generator = new FlakeGenerator(Layout, 1, NoWait with { MaxWait = TimeSpan.FromSeconds(1) }, _clock);
        generator.Fill(new long[6 * 4096]);
        var waited = false;
        _clock.PauseOnNextRead = () => _clock.PauseOnNextRead = () =>
        {
            waited = true;
            _clock.Advance(1);
        };

        generator.Fill(new long[4096]);
        Assert.True(waited);

        // A wall clock that is stuck while time passes: the call must end.
        void TimePassesButTheWallClockIsStuck()
        {
            _clock.Advance(100);
            _clock.Step(-100);
            _clock.PauseOnNextRead = TimePassesButTheWallClockIsStuck;
        }

        _clock.PauseOnNextRead = TimePassesButTheWallClockIsStuck;
        Assert.Equal(Refusal.Busy, Assert.Throws<FlakeRefusedException>(() => generator.Next()).Reason);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public void A_step_back_within_the_lead_is_not_noticed(int step)
    {
        var generator = new FlakeGenerator(Layout, 1, NoWait, _clock);
        var before = generator.Next();

        _clock.Step(-step);

        Assert.True(generator.Next() > before);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(55)]
    public void A_small_step_back_is_waited_out(int step)
    {
        var generator = new FlakeGenerator(Layout, 1, NoWait, _clock);
        var before = generator.Next();

        _clock.Step(-step);
        Assert.Equal(0, generator.TryFill(new long[1], out var refusal));
        Assert.Equal(Refusal.Busy, refusal); // Would wait, if it were allowed to.

        _clock.Advance(step - 5);
        Assert.True(generator.Next() > before);
    }

    [Fact]
    public void A_large_step_back_is_refused_until_the_clock_catches_up()
    {
        var generator = new FlakeGenerator(Layout, 1, NoWait with { MaxWait = TimeSpan.FromSeconds(1) }, _clock);
        var before = generator.Next();

        _clock.Step(-3_600_000);
        var error = Assert.Throws<FlakeRefusedException>(() => generator.Next());
        Assert.Equal(Refusal.ClockMovedBack, error.Reason);
        Assert.Equal(3_600_000, generator.LeadMs);

        _clock.Advance(3_600_000);
        Assert.True(generator.Next() > before);
    }

    [Fact]
    public void A_thread_paused_between_its_two_reads_does_not_see_a_step_back()
    {
        var generator = new FlakeGenerator(Layout, 1, NoWait, _clock);
        var other = 0L;
        _clock.PauseOnNextRead = () =>
        {
            _clock.Advance(10_000);
            other = generator.Next(); // Another thread, while this one is paused.
        };

        Assert.True(generator.Next() > other);
    }

    [Fact]
    public void Times_the_layout_cannot_hold_are_refused()
    {
        var generator = new FlakeGenerator(Layout, 1, NoWait, _clock);

        _clock.Step((FlakeLayout.DefaultEpoch - ManualClock.Noon).TotalMilliseconds - 1);
        Assert.Equal(Refusal.ClockOutOfRange, Assert.Throws<FlakeRefusedException>(() => generator.Next()).Reason);

        _clock.Step((Layout.LastTime - FlakeLayout.DefaultEpoch).TotalMilliseconds + 1);
        var last = new long[4096];
        generator.Fill(last);
        Assert.Equal(Layout.LastTime, Layout.Decode(last[^1]).Time);
        Assert.Equal(0, generator.TryFill(last, out _)); // Must not run over into the sign bit.

        _clock.Step(1);
        Assert.Equal(Refusal.ClockOutOfRange, Assert.Throws<FlakeRefusedException>(() => generator.Next()).Reason);
    }

    [Fact]
    public void Ids_stay_between_the_two_ends_of_the_lease()
    {
        var generator = new FlakeGenerator(Layout, 1, NoWait, _clock, fromMs: _clock.WallMs + 3, untilMs: _clock.WallMs + 5);
        var ids = new long[100_000];

        var count = generator.TryFill(ids, out var refusal);

        Assert.Equal(2 * 4096, count);
        Assert.Equal(Refusal.ClockPastLease, refusal);
        Assert.Equal(ManualClock.Noon.AddMilliseconds(3), Layout.Decode(ids[0]).Time);
        Assert.Equal(ManualClock.Noon.AddMilliseconds(4), Layout.Decode(ids[count - 1]).Time);

        generator.Extend(_clock.WallMs + 6, long.MaxValue);
        Assert.Equal(4096, generator.TryFill(ids, out _));
        generator.Extend(_clock.WallMs + 1, 0); // An old answer that arrives late changes nothing.
        _clock.Advance(5);
        Assert.Equal(Refusal.ClockPastLease, Assert.Throws<FlakeRefusedException>(() => generator.Next()).Reason);
    }

    [Fact]
    public void Nothing_is_issued_after_the_deadline_even_if_the_wall_clock_stands_still()
    {
        var generator = new FlakeGenerator(Layout, 1, NoWait, _clock, deadline: 100);
        _clock.Advance(99);
        generator.Next();

        _clock.Advance(1);
        _clock.Step(-1);

        Assert.Equal(Refusal.LeaseExpired, Assert.Throws<FlakeRefusedException>(() => generator.Next()).Reason);
        generator.Extend(long.MaxValue, 200);
        generator.Next();
    }

    [Fact]
    public void Close_reports_the_first_time_that_was_never_used()
    {
        var unused = new FlakeGenerator(Layout, 1, NoWait, _clock, fromMs: _clock.WallMs);
        Assert.Equal(_clock.WallMs, unused.Close());

        var oneId = new FlakeGenerator(Layout, 1, NoWait, _clock);
        oneId.Next();
        Assert.Equal(_clock.WallMs + 1, oneId.Close());
        Assert.Equal(_clock.WallMs + 1, oneId.Close());

        var fullMillisecond = new FlakeGenerator(Layout, 1, NoWait, _clock);
        fullMillisecond.Fill(new long[4096]);
        Assert.Equal(_clock.WallMs + 1, fullMillisecond.Close());
        Assert.Equal(Refusal.Closed, Assert.Throws<FlakeRefusedException>(() => fullMillisecond.Next()).Reason);
    }

    [Fact]
    public void An_id_can_not_slip_out_after_close()
    {
        var generator = new FlakeGenerator(Layout, 1, NoWait, _clock);
        var nextUnused = 0L;
        _clock.PauseOnNextRead = () =>
        {
            _clock.Advance(10);
            nextUnused = generator.Close();
        };

        Assert.Equal(0, generator.TryFill(new long[1], out var refusal));
        Assert.Equal(Refusal.Closed, refusal);
        Assert.NotEqual(0, nextUnused);
    }

    [Fact]
    public void Bad_settings_are_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FlakeGenerator(Layout, 1024));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FlakeGenerator(Layout, -1));
        Assert.Throws<ArgumentException>(() => new FlakeGenerator(Layout, 1, new GeneratorOptions { MaxLeadMs = -1 }));
        Assert.Throws<ArgumentException>(() => new FlakeGenerator(Layout, 1, new GeneratorOptions { MaxWait = TimeSpan.FromHours(1) }));
    }

    /// <summary>
    /// The rules again, written the obvious way: separate fields, one ID at a time, no packing and no swap. The
    /// generator must give exactly the same IDs and the same refusals on random clocks.
    /// </summary>
    [Fact]
    public void Same_answers_as_a_simple_sequential_model()
    {
        for (var seed = 0; seed < 200; seed++)
        {
            var random = new Random(seed);
            var layout = new FlakeLayout(10, 6);
            var clock = new ManualClock();
            var options = new GeneratorOptions
            {
                MaxLeadMs = random.Next(4),
                MaxStepBackMs = random.Next(20),
                MaxWait = TimeSpan.Zero,
            };
            var generator = new FlakeGenerator(layout, 9, options, clock);
            var (lastMs, lastSequence) = (0L, 0);
            for (var turn = 0; turn < 300; turn++)
            {
                switch (random.Next(4))
                {
                    case 0:
                        clock.Advance(random.Next(4));
                        break;
                    case 1:
                        clock.Step(random.Next(-25, 25));
                        break;
                }

                var ids = new long[random.Next(1, 150)];
                var count = generator.TryFill(ids, out var refusal);

                var expected = Refusal.None;
                for (var i = 0; i < ids.Length; i++)
                {
                    var (ms, sequence) = clock.WallMs > lastMs ? (clock.WallMs, 0) : (lastMs, lastSequence + 1);
                    if (sequence == 64)
                    {
                        (ms, sequence) = (ms + 1, 0);
                    }

                    var tooFarBy = ms - clock.WallMs - options.MaxLeadMs;
                    if (tooFarBy > 0)
                    {
                        expected = tooFarBy - 1 > options.MaxStepBackMs ? Refusal.ClockMovedBack : Refusal.Busy;
                        Assert.Equal(i, count);
                        break;
                    }

                    Assert.Equal(new FlakeParts(DateTimeOffset.FromUnixTimeMilliseconds(ms), 9, sequence), layout.Decode(ids[i]));
                    (lastMs, lastSequence) = (ms, sequence);
                }

                Assert.Equal(expected, refusal);
            }
        }
    }

    private static void AssertAscending(ReadOnlySpan<long> ids)
    {
        for (var i = 1; i < ids.Length; i++)
        {
            Assert.True(ids[i] > ids[i - 1]);
        }
    }
}
