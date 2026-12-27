// One process that makes IDs and appends them to files, one file per thread, 8 bytes per ID. The process tests start
// several of these, then stop, freeze or kill them.
//
// It prints a line whenever something changes:
//   holding <node> <fence>
//   refused <reason>
//   done
using System.Runtime.InteropServices;
using FlakeId.Core;
using FlakeId.Leasing;

var options = args.Select(a => a.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
var threads = int.Parse(options["threads"]);
var idsPerThread = long.Parse(options["ids"]);
var clock = new ShiftedClock(TimeSpan.FromSeconds(double.Parse(options.GetValueOrDefault("clock-offset-seconds", "0"))));
var slow = options.ContainsKey("slow"); // For runs that end with a kill, to keep the files small.
var giveUp = options.ContainsKey("give-up");

await using var store = options.TryGetValue("postgres", out var connection)
    ? SqlLeaseStore.Postgres(connection)
    : SqlLeaseStore.Sqlite(options["sqlite"], clock);
await using var node = new FlakeNode(store, FlakeLayout.Default, new FlakeNodeOptions
{
    LeaseDuration = TimeSpan.FromSeconds(double.Parse(options["lease-seconds"])),
    LastNode = int.Parse(options["numbers"]) - 1,
}, clock);
await node.StartAsync();

var refusedForGood = false;
var workers = Enumerable.Range(0, threads).Select(i => new Thread(() => Work(i))).ToList();
workers.ForEach(w => w.Start());
workers.ForEach(w => w.Join());
if (refusedForGood)
{
    return 3;
}

Console.WriteLine("done");
return 0;

void Work(int thread)
{
    using var file = new FileStream($"{options["out"]}-{thread}.ids", FileMode.CreateNew, FileAccess.Write, FileShare.Read, bufferSize: 0);
    Span<long> ids = new long[512];
    var fence = -1L;
    var refused = Refusal.None;
    for (var made = 0L; made < idsPerThread;)
    {
        var count = node.TryFill(ids[..(int)Math.Min(ids.Length, idsPerThread - made)], out var refusal);
        file.Write(MemoryMarshal.AsBytes(ids[..count]));
        made += count;
        if (thread == 0 && count > 0 && node.Lease is { } lease && lease.Fence != fence)
        {
            fence = lease.Fence;
            Console.WriteLine($"holding {lease.Node} {lease.Fence}");
        }

        if (thread == 0 && refusal != refused && refusal != Refusal.None)
        {
            Console.WriteLine($"refused {refusal}");
        }

        if (slow)
        {
            Thread.Sleep(1);
        }

        refused = refusal;
        if (refusal != Refusal.None)
        {
            if (giveUp)
            {
                refusedForGood = true;
                return;
            }

            Thread.Sleep(5);
        }
    }
}

internal sealed class ShiftedClock(TimeSpan offset) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
}
