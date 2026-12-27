// dotnet run -c Release --project bench/FlakeId.Bench                          the generators
// dotnet run -c Release --project bench/FlakeId.Bench -- http://localhost:8207  a running service
using System.Diagnostics;
using FlakeId.Bench;
using FlakeId.Core;

if (args.Length > 0)
{
    await MeasureHttp(new Uri(args[0]), "/ids", idsPerRequest: 1);
    await MeasureHttp(new Uri(args[0]), "/ids/batch?count=1000", idsPerRequest: 1000);
    return;
}

const int Rounds = 7;
const int IdsPerRound = 2_000_000;
var layout = FlakeLayout.Default;

Console.WriteLine($"{Environment.ProcessorCount} hardware threads. Median of {Rounds} rounds of {IdsPerRound:N0} IDs, lowest and highest in brackets.");
Console.WriteLine();
Console.WriteLine("On a clock that runs 1,000 times too fast, so the limit of 4,096 IDs per millisecond is never reached:");
foreach (var threads in new[] { 1, 2, 4, 8 })
{
    Measure("Lock-free", threads, () => new FlakeGenerator(layout, 1, clock: new FastClock()).Next);
    Measure("Lock", threads, () => new LockedGenerator(layout, 1, new FastClock()).Next);
}

Measure("Lock-free, batches of 100", 8, () => Batches(new FlakeGenerator(layout, 1, clock: new FastClock())), perCall: 100);

Console.WriteLine();
Console.WriteLine("On the real clock, where the layout allows 4,096,000 per second:");
foreach (var threads in new[] { 1, 8 })
{
    Measure("Lock-free", threads, () => new FlakeGenerator(layout, 1).Next);
}

static Func<long> Batches(FlakeGenerator generator) => () =>
{
    Span<long> ids = stackalloc long[100];
    generator.Fill(ids);
    return ids[99];
};

static void Measure(string name, int threads, Func<Func<long>> create, int perCall = 1)
{
    var rates = new double[Rounds];
    for (var round = -1; round < Rounds; round++) // Round -1 is for the JIT compiler.
    {
        var next = create();
        var calls = IdsPerRound / perCall / threads;
        using var ready = new Barrier(threads + 1);
        var workers = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
        {
            ready.SignalAndWait();
            for (var i = 0; i < calls; i++)
            {
                next();
            }
        })).ToList();
        workers.ForEach(w => w.Start());
        ready.SignalAndWait();
        var watch = Stopwatch.StartNew();
        workers.ForEach(w => w.Join());
        if (round >= 0)
        {
            rates[round] = (double)calls * threads * perCall / watch.Elapsed.TotalSeconds / 1e6;
        }
    }

    Array.Sort(rates);
    Console.WriteLine($"  {name,-26} {threads} threads  {rates[Rounds / 2],7:F1} million/s  ({rates[0]:F1} to {rates[^1]:F1})");
}

static async Task MeasureHttp(Uri server, string path, int idsPerRequest)
{
    const int Clients = 16;
    var duration = TimeSpan.FromSeconds(8);
    using var http = new HttpClient { BaseAddress = server };
    for (var i = 0; i < 500; i++)
    {
        (await http.PostAsync(path, null)).EnsureSuccessStatusCode();
    }

    var watch = Stopwatch.StartNew();
    var times = await Task.WhenAll(Enumerable.Range(0, Clients).Select(_ => Task.Run(async () =>
    {
        var mine = new List<double>();
        while (watch.Elapsed < duration)
        {
            var start = Stopwatch.GetTimestamp();
            using var answer = await http.PostAsync(path, null);
            answer.EnsureSuccessStatusCode();
            await answer.Content.ReadAsByteArrayAsync();
            mine.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }

        return mine;
    })));
    var seconds = watch.Elapsed.TotalSeconds;
    var all = times.SelectMany(t => t).Order().ToList();
    Console.WriteLine(
        $"POST {path}: {Clients} clients, {all.Count / seconds:N0} requests/s, {all.Count * (long)idsPerRequest / seconds:N0} IDs/s, "
        + $"p50 {all[all.Count / 2]:F2} ms, p99 {all[(int)(all.Count * 0.99)]:F2} ms");
}

/// <summary>Reads the same two system clocks as the real one, so a read costs the same, but wall time passes faster.</summary>
internal sealed class FastClock : TimeProvider
{
    private readonly DateTimeOffset _start = System.GetUtcNow();

    public override DateTimeOffset GetUtcNow()
    {
        var now = base.GetUtcNow();
        return now + ((now - _start) * 1000);
    }
}
