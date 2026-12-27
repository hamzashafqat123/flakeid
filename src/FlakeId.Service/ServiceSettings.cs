using FlakeId.Core;
using FlakeId.Leasing;

namespace FlakeId.Service;

/// <summary>The "Flake" section of the configuration. Environment variables look like Flake__LeaseSeconds.</summary>
public sealed class ServiceSettings
{
    /// <summary>Use PostgreSQL for leases. Empty means a SQLite file, which only works on one machine.</summary>
    public string PostgresConnection { get; set; } = "";

    /// <summary>Relative paths start at the application folder.</summary>
    public string SqlitePath { get; set; } = "data/leases.db";

    public double LeaseSeconds { get; set; } = 30;

    public int NodeBits { get; set; } = 10;

    public int SequenceBits { get; set; } = 12;

    public DateTimeOffset Epoch { get; set; } = FlakeLayout.DefaultEpoch;

    public int FirstNode { get; set; }

    public int? LastNode { get; set; }

    /// <summary>Serves the demo page's lab, which freezes nodes and moves their clocks. It has its own node numbers.</summary>
    public bool Lab { get; set; } = true;

    public FlakeLayout CreateLayout() => new(NodeBits, SequenceBits, Epoch);

    public FlakeNodeOptions CreateNodeOptions() => new()
    {
        LeaseDuration = TimeSpan.FromSeconds(LeaseSeconds),
        FirstNode = FirstNode,
        LastNode = LastNode,
    };

    public SqlLeaseStore CreateStore()
    {
        if (!string.IsNullOrWhiteSpace(PostgresConnection))
        {
            return SqlLeaseStore.Postgres(PostgresConnection);
        }

        var path = Path.GetFullPath(SqlitePath, AppContext.BaseDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return SqlLeaseStore.Sqlite(path);
    }
}
