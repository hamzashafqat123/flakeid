using System.Data.Common;
using System.Globalization;
using FlakeId.Core;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace FlakeId.Leasing;

/// <summary>
/// Leases in SQL. Every operation is a single UPDATE in its own transaction. SQLite serves processes on
/// one machine, PostgreSQL serves many machines.
/// </summary>
public sealed class SqlLeaseStore : ILeaseStore, IAsyncDisposable
{
    private const int CommandTimeoutSeconds = 5;

    private readonly DbDataSource _database;
    private readonly TimeProvider? _clock; // null: use the clock of the database server
    private readonly string _now;
    private readonly string _greatest;
    private readonly string _skipLocked;
    private readonly string _oneAtATime;

    internal SqlLeaseStore(DbDataSource database, bool postgres, TimeProvider? clock)
    {
        _database = database;
        _clock = clock;
        _now = clock is null ? "floor(extract(epoch FROM clock_timestamp()) * 1000)::bigint" : "@now";
        _greatest = postgres ? "greatest" : "max";
        _skipLocked = postgres ? "FOR UPDATE SKIP LOCKED" : "";
        // Two servers may create the tables at the same moment. SQLite transactions take the write lock when they begin.
        _oneAtATime = postgres ? "SELECT pg_advisory_xact_lock(7310582041);" : "";
    }

    /// <summary>A database file on a local disk. All processes must run on this machine and so share its clock.</summary>
    public static SqlLeaseStore Sqlite(string path, TimeProvider? clock = null)
    {
        var settings = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false };
        return new SqlLeaseStore(
            SqliteFactory.Instance.CreateDataSource(settings.ConnectionString), postgres: false, clock ?? TimeProvider.System);
    }

    /// <summary>A PostgreSQL server. Expiry is judged by its clock alone.</summary>
    public static SqlLeaseStore Postgres(string connectionString) => Postgres(connectionString, clock: null);

    internal static SqlLeaseStore Postgres(string connectionString, TimeProvider? clock)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        // A confirmed lease must survive a crash of the server, even if the server's default says otherwise.
        settings.Options = $"{settings.Options} -c synchronous_commit=on".Trim();
        return new SqlLeaseStore(NpgsqlDataSource.Create(settings), postgres: true, clock);
    }

    public async Task InitializeAsync(FlakeLayout layout, CancellationToken cancel = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancel);
        await using var transaction = await connection.BeginTransactionAsync(cancel);
        await using var create = Command(
            connection,
            $"""
            {_oneAtATime}
            CREATE TABLE IF NOT EXISTS flake_layout (
                id            integer PRIMARY KEY CHECK (id = 1),
                node_bits     integer NOT NULL,
                sequence_bits integer NOT NULL,
                epoch_ms      bigint  NOT NULL);
            CREATE TABLE IF NOT EXISTS flake_nodes (
                node       integer PRIMARY KEY,
                fence      bigint NOT NULL,
                owner      text,
                from_ms    bigint NOT NULL,
                free_at_ms bigint NOT NULL);
            INSERT INTO flake_layout (id, node_bits, sequence_bits, epoch_ms)
                VALUES (1, @node_bits, @sequence_bits, @epoch_ms) ON CONFLICT DO NOTHING;
            WITH RECURSIVE numbers(n) AS (SELECT 0 UNION ALL SELECT n + 1 FROM numbers WHERE n < @max_node)
                INSERT INTO flake_nodes (node, fence, from_ms, free_at_ms) SELECT n, 0, 0, 0 FROM numbers
                WHERE NOT EXISTS (SELECT 1 FROM flake_nodes);
            """,
            ("@node_bits", layout.NodeBits),
            ("@sequence_bits", layout.SequenceBits),
            ("@epoch_ms", layout.EpochMs),
            ("@max_node", layout.MaxNode));
        create.Transaction = transaction;
        await create.ExecuteNonQueryAsync(cancel);

        await using var read = Command(connection, "SELECT node_bits, sequence_bits, epoch_ms FROM flake_layout");
        read.Transaction = transaction;
        await using (var row = await read.ExecuteReaderAsync(cancel))
        {
            await row.ReadAsync(cancel);
            var (nodeBits, sequenceBits, epochMs) = (row.GetInt32(0), row.GetInt32(1), row.GetInt64(2));
            if ((nodeBits, sequenceBits, epochMs) != (layout.NodeBits, layout.SequenceBits, layout.EpochMs))
            {
                throw new InvalidOperationException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"The lease store was created for {nodeBits} node bits, {sequenceBits} sequence bits and epoch {epochMs}, not {layout.NodeBits}, {layout.SequenceBits} and {layout.EpochMs}. IDs of two layouts can collide."));
            }
        }

        await transaction.CommitAsync(cancel);
    }

    public Task<NodeLease?> AcquireAsync(
        string owner, int firstNode, int lastNode, TimeSpan duration, CancellationToken cancel = default) =>
        // On the right of "=" the columns still have their old values, so from_ms gets the previous mark.
        // The number that has been free the longest is taken first.
        QueryAsync(
            $"""
            UPDATE flake_nodes
            SET fence = fence + 1, owner = @owner, from_ms = free_at_ms, free_at_ms = {_greatest}(free_at_ms, {_now} + @duration)
            WHERE node = (
                SELECT node FROM flake_nodes
                WHERE free_at_ms <= {_now} AND node BETWEEN @first AND @last
                ORDER BY free_at_ms, node LIMIT 1 {_skipLocked})
            RETURNING node, fence, from_ms, free_at_ms
            """,
            row => new NodeLease(row.GetInt32(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3)),
            cancel,
            ("@owner", owner),
            ("@first", firstNode),
            ("@last", lastNode),
            ("@duration", (long)duration.TotalMilliseconds));

    public Task<long?> RenewAsync(NodeLease lease, TimeSpan duration, CancellationToken cancel = default) =>
        // An expired lease may be renewed as long as the fence is the same: nobody else has had the number.
        QueryAsync<long?>(
            $"""
            UPDATE flake_nodes SET free_at_ms = {_greatest}(free_at_ms, {_now} + @duration)
            WHERE node = @node AND fence = @fence
            RETURNING free_at_ms
            """,
            row => row.GetInt64(0),
            cancel,
            ("@node", lease.Node),
            ("@fence", lease.Fence),
            ("@duration", (long)duration.TotalMilliseconds));

    public Task ReleaseAsync(NodeLease lease, long nextUnusedMs, CancellationToken cancel = default) =>
        // The fence goes up here too, so a renewal still on its way cannot bring the lease back.
        QueryAsync<long?>(
            """
            UPDATE flake_nodes SET fence = fence + 1, owner = NULL, free_at_ms = @next
            WHERE node = @node AND fence = @fence AND @next BETWEEN from_ms AND free_at_ms
            RETURNING node
            """,
            row => row.GetInt64(0),
            cancel,
            ("@node", lease.Node),
            ("@fence", lease.Fence),
            ("@next", nextUnusedMs));

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    private async Task<T?> QueryAsync<T>(
        string sql, Func<DbDataReader, T> read, CancellationToken cancel, params (string Name, object Value)[] values)
    {
        await using var connection = await _database.OpenConnectionAsync(cancel);
        // An explicit transaction, so that a commit that has to wait for another process is retried or reported.
        await using var transaction = await connection.BeginTransactionAsync(cancel);
        await using var command = Command(connection, sql, values);
        command.Transaction = transaction;
        T? result;
        await using (var rows = await command.ExecuteReaderAsync(cancel))
        {
            result = await rows.ReadAsync(cancel) ? read(rows) : default;
        }

        await transaction.CommitAsync(cancel);
        return result;
    }

    private DbCommand Command(DbConnection connection, string sql, params (string Name, object Value)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = CommandTimeoutSeconds;
        if (_clock is not null && sql.Contains("@now", StringComparison.Ordinal))
        {
            Add("@now", _clock.GetUtcNow().ToUnixTimeMilliseconds());
        }

        foreach (var (name, value) in values)
        {
            Add(name, value);
        }

        return command;

        void Add(string name, object value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }
}
