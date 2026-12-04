using OnyxNet.Core.Interfaces;

namespace OnyxNet.Storage.Repositories;

public sealed class SettingsStore : ISettingsStore
{
    private readonly Database _db;
    public SettingsStore(Database db) => _db = db;

    public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Value FROM AppSettings WHERE Key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }, ct);

    public Task SetAsync(string key, string value, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO AppSettings(Key, Value, UpdatedAt) VALUES($k, $v, $t)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value, UpdatedAt = excluded.UpdatedAt
            """;
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }, ct);
}
