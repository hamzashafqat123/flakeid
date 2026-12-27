using System.Numerics;
using FlakeId.Core;

namespace FlakeId.Tests;

/// <summary>Real threads on one generator, while the clock is pushed back and forth under them.</summary>
public class ManyThreadsTests
{
    private const int Threads = 8;
    private const int IdsPerThread = 3_000_000;
    private const int Milliseconds = 1 << 16;

    [Fact]
    public void No_id_is_repeated_among_24_million()
    {
        var clock = new ManualClock();
        var layout = FlakeLayout.Default;
        var generator = new FlakeGenerator(layout, 5, new GeneratorOptions { MaxWait = TimeSpan.Zero }, clock);
        var startTick = clock.WallMs - layout.EpochMs;

        // One bit for every ID this node could make in 65 seconds: 32 MB.
        var seen = new long[Milliseconds * (long)layout.IdsPerMillisecond / 64];
        var (repeated, outOfOrder, stepsBack, bigStepsBack) = (0, 0, 0, 0);

        RunThreads(thread =>
        {
            var random = new Random(thread);
            Span<long> ids = stackalloc long[64];
            var last = -1L;
            for (var made = 0; made < IdsPerThread;)
            {
                switch (random.Next(1000))
                {
                    case < 10:
                        clock.Step(1);
                        break;
                    case 20:
                        clock.Step(-random.Next(1, 40));
                        Interlocked.Increment(ref stepsBack);
                        break;
                    case 21 when random.Next(20) == 0:
                        clock.Step(-random.Next(100, 500));
                        Interlocked.Increment(ref bigStepsBack);
                        break;
                }

                // Mostly one at a time, which is where threads collide the most.
                var wanted = Math.Min(random.Next(3) == 0 ? random.Next(1, 65) : 1, IdsPerThread - made);
                var count = generator.TryFill(ids[..wanted], out var refusal);
                foreach (var id in ids[..count])
                {
                    outOfOrder += id > last ? 0 : 1;
                    last = id;
                    var bit = (((id >> 22) - startTick) << 12) | (id & 4095);
                    var mask = 1L << (int)(bit & 63);
                    if ((Interlocked.Or(ref seen[bit >> 6], mask) & mask) != 0)
                    {
                        Interlocked.Increment(ref repeated);
                    }
                }

                made += count;
                if (refusal != Refusal.None)
                {
                    clock.Step(3);
                }
            }
        });

        Assert.Equal((0, 0), (repeated, outOfOrder));
        Assert.Equal(Threads * (long)IdsPerThread, seen.Sum(word => (long)BitOperations.PopCount((ulong)word)));
        Assert.True(stepsBack > 100 && bigStepsBack > 5, $"The clock was hardly disturbed: {stepsBack}, {bigStepsBack}.");
    }

    [Fact]
    public void Closing_while_threads_are_busy_leaves_nothing_at_or_after_the_reported_time()
    {
        for (var round = 0; round < 200; round++)
        {
            var clock = new ManualClock();
            var generator = new FlakeGenerator(FlakeLayout.Default, 5, clock: clock);
            var lasts = new long[Threads];
            var nextUnused = 0L;
            RunThreads(thread =>
            {
                var ids = new long[1];
                for (var i = 0; ; i++)
                {
                    if (thread == 0 && i == 200)
                    {
                        nextUnused = generator.Close();
                    }

                    Assert.True(i < 1_000_000, "The generator was closed and went on.");
                    if (generator.TryFill(ids, out var refusal) == 0)
                    {
                        Assert.Equal(Refusal.Closed, refusal);
                        return;
                    }

                    lasts[thread] = ids[0];
                    clock.Step(1); // Every ID is in a new millisecond, so one ID too many is visible.
                }
            });

            Assert.True(FlakeLayout.Default.Decode(lasts.Max()).Time.ToUnixTimeMilliseconds() < nextUnused);
        }
    }

    private static void RunThreads(Action<int> work)
    {
        using var together = new Barrier(Threads);
        var errors = new Exception?[Threads];
        var threads = Enumerable.Range(0, Threads).Select(i => new Thread(() =>
        {
            try
            {
                together.SignalAndWait();
                work(i);
            }
            catch (Exception error)
            {
                errors[i] = error;
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        Assert.All(errors, Assert.Null);
    }
}
