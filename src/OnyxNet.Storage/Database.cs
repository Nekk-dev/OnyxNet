using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace OnyxNet.Storage;

/// <summary>
/// Owns the SQLite connection string, applies migrations and hands out short-lived connections.
/// SQLite connections are cheap and pooled by Microsoft.Data.Sqlite, so callers open one per operation.
/// </summary>
public sealed class Database
{
    private readonly string _connectionString;
    private readonly ILogger<Database> _log;

    public Database(string path, ILogger<Database> log)
    {
        _log = log;
        Path = path;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = path == ":memory:" ? SqliteOpenMode.Memory : SqliteOpenMode.ReadWriteCreate,
            Cache = path == ":memory:" ? SqliteCacheMode.Shared : SqliteCacheMode.Default,
        }.ToString();
    }

    public string Path { get; }

    private SqliteConnection? _keepAlive;

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        cmd.ExecuteNonQuery();
        return c;
    }

    /// <summary>Creates the database if needed and applies all pending migrations. Returns the schema version.</summary>
    public int Initialize()
    {
        if (Path == ":memory:")
            _keepAlive ??= Open(); // keeps the shared in-memory database alive for tests

        using var conn = Open();
        using (var wal = conn.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode = WAL;";
            wal.ExecuteNonQuery();
        }
        return Migrator.Apply(conn, _log);
    }
}
