using System.Text.Json.Serialization;
using FlakeId.Core;
using FlakeId.Leasing;

namespace FlakeId.Service;

/// <summary>A clock the demo page can move.</summary>
public sealed class LabClock : TimeProvider
{
    private long _offsetMs;

    public long OffsetMs
    {
        get => Volatile.Read(ref _offsetMs);
        set => Volatile.Write(ref _offsetMs, value);
    }

    public override DateTimeOffset GetUtcNow() => System.GetUtcNow().AddMilliseconds(OffsetMs);
}

/// <summary>One holder of one node number: which IDs it made while it had it.</summary>
public sealed record Tenure(int Node, long Fence, string Process)
{
    public DateTimeOffset First { get; set; }

    public DateTimeOffset Last { get; set; }

    public int Ids { get; set; }
}

/// <param name="State">issuing, waiting (no number free), refusing or frozen</param>
public sealed record LabProcess(
    string Name, string State, int? Node, long? Fence, double LeaseLeftSeconds, long ClockOffsetMs, string? Reason,
    [property: JsonConverter(typeof(FlakeJsonConverter))] long LastId, int Issued);

public sealed record LabState(int Issued, int Duplicates, IReadOnlyList<LabProcess> Processes, IReadOnlyList<Tenure> Tenures);

/// <summary>
/// The live part of the demo page: four nodes with clocks of their own compete for three node numbers. "Frozen"
/// stands for a process the operating system has stopped: it neither issues nor renews. The nodes are the real
/// <see cref="FlakeNode"/>, with a separate lease file. Runs only while somebody looks at the page.
/// </summary>
public sealed class Lab : BackgroundService
{
    private const int Numbers = 3;
    private const int IdsPerTurn = 25;
    private const int MaxRemembered = 1_000_000;
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan Turn = TimeSpan.FromMilliseconds(500);

    private readonly object _lock = new();
    private readonly SqlLeaseStore _store;
    private readonly Member[] _members;
    private readonly HashSet<long> _seen = [];
    private readonly List<Tenure> _tenures = [];
    private readonly ILogger<Lab> _log;
    private long _lastViewed = -1;
    private int _duplicates;

    public Lab(ILogger<Lab> log)
    {
        _log = log;
        var path = Path.Combine(AppContext.BaseDirectory, "data", "lab.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Delete(path); // These IDs are thrown away, so forgetting the marks is fine here. Never do this with real ones.
        _store = SqlLeaseStore.Sqlite(path);
        _members = Array.ConvertAll(["A", "B", "C", "D"], name => new Member(name, _store));
    }

    public LabState View()
    {
        lock (_lock)
        {
            _lastViewed = TimeProvider.System.GetTimestamp();
            return new LabState(
                _seen.Count,
                _duplicates,
                Array.ConvertAll(_members, m => m.Describe()),
                _tenures.TakeLast(8).Reverse().Select(t => t with { }).ToArray());
        }
    }

    public bool Change(string process, Action<LabClock> clock, bool? frozen)
    {
        lock (_lock)
        {
            if (Array.Find(_members, m => m.Name == process) is not { } member)
            {
                return false;
            }

            clock(member.Clock);
            member.Frozen = frozen ?? member.Frozen;
            return true;
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        foreach (var member in _members)
        {
            await member.Generator.DisposeAsync();
        }

        await _store.DisposeAsync();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _store.InitializeAsync(FlakeLayout.Default, stoppingToken);
        using var timer = new PeriodicTimer(Turn);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!Watched())
            {
                continue;
            }

            foreach (var member in _members)
            {
                try
                {
                    if (!member.Frozen)
                    {
                        await member.Generator.MaintainAsync(stoppingToken);
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    _log.LogWarning(error, "Lab process {Name} could not reach its lease file.", member.Name);
                }

                lock (_lock)
                {
                    Issue(member);
                }
            }
        }
    }

    private bool Watched()
    {
        lock (_lock)
        {
            return _lastViewed >= 0 && TimeProvider.System.GetElapsedTime(_lastViewed) < TimeSpan.FromSeconds(3);
        }
    }

    private void Issue(Member member)
    {
        if (member.Frozen)
        {
            return;
        }

        if (_seen.Count > MaxRemembered)
        {
            _seen.Clear(); // Start a new count instead of growing without end.
        }

        Span<long> ids = stackalloc long[IdsPerTurn];
        var count = member.Generator.TryFill(ids, out var refusal);
        member.Refusal = refusal;
        foreach (var id in ids[..count])
        {
            _duplicates += _seen.Add(id) ? 0 : 1;
        }

        if (count > 0 && member.Generator.Lease is { } lease)
        {
            member.LastId = ids[count - 1];
            member.Issued += count;
            var tenure = _tenures.Find(t => t.Node == lease.Node && t.Fence == lease.Fence);
            if (tenure is null)
            {
                tenure = new Tenure(lease.Node, lease.Fence, member.Name) { First = FlakeLayout.Default.Decode(ids[0]).Time };
                _tenures.Add(tenure);
            }

            tenure.Last = FlakeLayout.Default.Decode(member.LastId).Time;
            tenure.Ids += count;
        }
    }

    private sealed class Member
    {
        public Member(string name, SqlLeaseStore store)
        {
            Name = name;
            Generator = new FlakeNode(store, FlakeLayout.Default, new FlakeNodeOptions
            {
                Owner = name,
                LeaseDuration = LeaseDuration,
                LastNode = Numbers - 1,
                // The page never asks for more than the layout allows, so waiting would only slow it down.
                Generator = new GeneratorOptions { MaxWait = TimeSpan.FromMilliseconds(100) },
            }, Clock);
        }

        public string Name { get; }

        public LabClock Clock { get; } = new();

        public FlakeNode Generator { get; }

        public bool Frozen { get; set; }

        public Refusal Refusal { get; set; } = Refusal.NoLease;

        public long LastId { get; set; }

        public int Issued { get; set; }

        public LabProcess Describe()
        {
            var lease = Generator.Lease;
            var state = Frozen ? "frozen" : Refusal switch
            {
                Refusal.None => "issuing",
                Refusal.NoLease => "waiting",
                _ => "refusing",
            };
            var left = lease is null ? 0 : (lease.UntilMs - TimeProvider.System.GetUtcNow().ToUnixTimeMilliseconds()) / 1000.0;
            return new LabProcess(
                Name,
                state,
                lease?.Node,
                lease?.Fence,
                Math.Max(0, Math.Round(left, 1)),
                Clock.OffsetMs,
                state == "refusing" ? FlakeRefusedException.Describe(Refusal) : null,
                LastId,
                Issued);
        }
    }
}

public static class LabEndpoints
{
    public static void MapLab(this WebApplication app)
    {
        var lab = app.MapGroup("/lab").WithTags("Demo lab");
        lab.MapGet("/", (Lab it) => it.View()).WithSummary("Four processes competing for three node numbers");
        lab.MapPost("/{process}/freeze", (Lab it, string process) => Answer(it.Change(process, _ => { }, frozen: true)))
            .WithSummary("Stop a process without warning");
        lab.MapPost("/{process}/thaw", (Lab it, string process) => Answer(it.Change(process, _ => { }, frozen: false)))
            .WithSummary("Let a stopped process continue");
        lab.MapPost("/{process}/clock", IResult (Lab it, string process, long offsetMs) =>
                offsetMs is < -86_400_000 or > 86_400_000
                    ? TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["offsetMs"] = ["At most one day either way."] })
                    : Answer(it.Change(process, clock => clock.OffsetMs = offsetMs, frozen: null)))
            .WithSummary("Set how far a process's clock is off");
    }

    private static IResult Answer(bool found) => found ? TypedResults.NoContent() : TypedResults.NotFound();
}
