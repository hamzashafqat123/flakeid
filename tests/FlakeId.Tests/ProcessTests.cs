using FlakeId.Core;

namespace FlakeId.Tests;

/// <summary>Several operating system processes, one lease store, and every ID they made written to disk.</summary>
[Collection(PostgresCollection.Name)]
public sealed class ProcessTests(PostgresServer postgres) : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly List<WorkerProcess> _workers = [];

    public void Dispose()
    {
        _workers.ForEach(w => w.Dispose());
        _folder.Dispose();
    }

    [Fact]
    public async Task Four_processes_with_four_threads_each_make_20_million_unique_ids() =>
        await RunTogether(processes: 4, idsPerThread: 1_250_000, SqliteStore);

    [Fact]
    public async Task Three_processes_sharing_postgres_make_6_million_unique_ids() =>
        await RunTogether(processes: 3, idsPerThread: 500_000, $"postgres={await postgres.CreateDatabaseAsync()}");

    [Fact]
    public async Task A_process_frozen_past_its_lease_never_repeats_an_id_of_its_successor()
    {
        // Both want the only number there is.
        var a = Start("a", "numbers=1", "threads=1", "ids=1000000000", "slow=1", "lease-seconds=2", SqliteStore);
        await a.WaitForLine("holding 0 1");
        a.Freeze();

        var b = Start("b", "numbers=1", "threads=1", "ids=1000000000", "slow=1", "lease-seconds=2", SqliteStore);
        await b.WaitForLine("holding 0 2");
        a.Thaw();
        await a.WaitForLine("", skip: 1); // It noticed.
        b.Kill();
        await a.WaitForLine("holding 0", skip: 1); // It gets the number back, with a new fence.
        a.Kill();

        var bs = IdFiles.Read(IdFile("b")).ToArray();
        Assert.DoesNotContain(IdFiles.Read(IdFile("a")), id => id >= bs[0] && id <= bs[^1]);
        Assert.Contains(IdFiles.Read(IdFile("a")), id => id < bs[0]);
        Assert.Contains(IdFiles.Read(IdFile("a")), id => id > bs[^1]);
        AssertNoRepeats();
    }

    [Fact]
    public async Task Killed_and_restarted_processes_never_repeat_an_id()
    {
        // Two numbers, two seconds of lease, five kills: numbers are reused all the time.
        for (var round = 0; round < 5; round++)
        {
            var worker = Start($"round{round}", "numbers=2", "threads=2", "ids=1000000000", "slow=1", "lease-seconds=2", SqliteStore);
            await worker.WaitForLine("holding");
            await Task.Delay(100);
            worker.Kill();
        }

        AssertNoRepeats();
        Assert.True(Files().SelectMany(IdFiles.Read).Select(id => FlakeLayout.Default.Decode(id).Node).Distinct().Count() <= 2);
    }

    [Fact]
    public async Task A_restart_with_the_clock_an_hour_back_is_refused()
    {
        var before = Start("before", "numbers=1", "threads=1", "ids=1000000000", "slow=1", "lease-seconds=2", SqliteStore);
        await before.WaitForLine("holding 0 1");
        before.Kill();

        var wrongClock = Start(
            "wrong", "numbers=1", "threads=1", "ids=1000", "lease-seconds=2", "clock-offset-seconds=-3600", "give-up=1", SqliteStore);
        Assert.Equal(3, await wrongClock.WaitForExit());
        Assert.Contains("refused NoLease", wrongClock.Output);

        var rightClock = Start("right", "numbers=1", "threads=1", "ids=1000", "lease-seconds=2", SqliteStore);
        Assert.Equal(0, await rightClock.WaitForExit());
        Assert.True(IdFiles.Read(IdFile("right")).First() > IdFiles.Read(IdFile("before")).Last());
        AssertNoRepeats();
    }

    [Fact]
    public void The_file_check_itself_notices_a_repeat()
    {
        WriteIds("one", 1, 2, 3, 9);
        WriteIds("two", 4, 9, 10);
        WriteIds("three", 11, 12, 12);

        Assert.Equal(new IdFiles.Result(10, 2, 1), IdFiles.Check(Files()));
    }

    private string SqliteStore => $"sqlite={_folder.File("leases.db")}";

    private async Task RunTogether(int processes, int idsPerThread, string store)
    {
        var workers = Enumerable.Range(0, processes)
            .Select(i => Start($"p{i}", "numbers=1024", "threads=4", $"ids={idsPerThread}", "lease-seconds=10", store))
            .ToList();
        foreach (var worker in workers)
        {
            Assert.True(await worker.WaitForExit() == 0, worker.Output);
        }

        Assert.Equal(new IdFiles.Result(processes * 4L * idsPerThread, 0, 0), IdFiles.Check(Files()));
    }

    private WorkerProcess Start(string name, params string[] arguments)
    {
        var worker = new WorkerProcess([$"out={_folder.File(name)}", .. arguments]);
        _workers.Add(worker);
        return worker;
    }

    private string IdFile(string name) => _folder.File($"{name}-0.ids");

    private string[] Files() => Directory.GetFiles(_folder.Location, "*.ids");

    private void AssertNoRepeats()
    {
        var result = IdFiles.Check(Files());
        Assert.True(result.Count > 0);
        Assert.Equal((0, 0), (result.Repeated, result.OutOfOrder));
    }

    private void WriteIds(string name, params long[] ids) =>
        File.WriteAllBytes(IdFile(name), ids.SelectMany(BitConverter.GetBytes).ToArray());
}
