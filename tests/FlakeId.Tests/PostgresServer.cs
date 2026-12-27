using MysticMind.PostgresEmbed;
using Npgsql;

namespace FlakeId.Tests;

/// <summary>
/// A real PostgreSQL 16 for the tests. CI provides one through FLAKEID_TEST_POSTGRES. Otherwise a private copy is
/// started as a child process. The first start downloads it, checksum verified, into .postgres in this repository.
/// </summary>
public sealed class PostgresServer : IAsyncLifetime
{
    private PgServer? _embedded;
    private string _connection = "";

    public async Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("FLAKEID_TEST_POSTGRES") is { Length: > 0 } given)
        {
            _connection = given;
            return;
        }

        var folder = Path.Combine(FindRepository(), ".postgres");
        Directory.CreateDirectory(folder);
        _embedded = new PgServer(new PgServerOptions
        {
            PgVersion = "16",
            DbDir = folder,
            BinariesDir = Path.Combine(folder, "binaries"),
            RequireChecksum = true,
            Locale = "C", // Exists on every machine.
            StartupTimeout = TimeSpan.FromSeconds(120),
            ShutdownTimeout = TimeSpan.FromSeconds(30),
            // Small on purpose: this runs next to an IDE on a laptop.
            ServerParams = new Dictionary<string, string>
            {
                ["shared_buffers"] = "16MB",
                ["max_connections"] = "40",
                ["max_wal_size"] = "64MB",
                ["min_wal_size"] = "32MB",
            },
        });
        await _embedded.StartAsync();
        _connection = $"Host=127.0.0.1;Port={_embedded.PgPort};Username={_embedded.PgUser};Database={_embedded.PgDbName}";
    }

    /// <summary>Creates an empty database and returns how to connect to it.</summary>
    public async Task<string> CreateDatabaseAsync()
    {
        var name = $"flakeid_{Guid.NewGuid():N}";
        await using var server = NpgsqlDataSource.Create(_connection);
        await using var create = server.CreateCommand($"CREATE DATABASE {name}");
        await create.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(_connection) { Database = name, MaxPoolSize = 12 }.ConnectionString;
    }

    public async Task DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        if (_embedded is not null)
        {
            await _embedded.DisposeAsync();
        }
    }

    private static string FindRepository()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "FlakeId.sln")))
            {
                return folder.FullName;
            }
        }

        return Path.Combine(Path.GetTempPath(), "flakeid");
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresServer>
{
    public const string Name = "postgres";
}
