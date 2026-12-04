using System.Globalization;
using OnyxNet.Core.Interfaces;

namespace OnyxNet.Storage.Repositories;

public sealed class TrustedItemStore : ITrustedItemStore
{
    private readonly Database _db;
    public TrustedItemStore(Database db) => _db = db;

    // Keys are compared case-insensitively because Windows paths and process names are.
    private static string Norm(string key) => key.Trim().ToLowerInvariant();

    public Task<bool> IsTrustedAsync(string kind, string key, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM TrustedItems WHERE Kind = $kind AND Key = $key";
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$key", Norm(key));
        return cmd.ExecuteScalar() is not null;
    }, ct);

    public Task AddAsync(string kind, string key, string? note, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO TrustedItems(Kind, Key, Note, AddedAt) VALUES($kind, $key, $note, $t)
            ON CONFLICT(Kind, Key) DO UPDATE SET Note = excluded.Note
            """;
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$key", Norm(key));
        cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }, ct);

    public Task RemoveAsync(string kind, string key, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM TrustedItems WHERE Kind = $kind AND Key = $key";
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$key", Norm(key));
        cmd.ExecuteNonQuery();
    }, ct);

    public Task<IReadOnlyList<TrustedItem>> ListAsync(string? kind = null, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Kind, Key, Note, AddedAt FROM TrustedItems WHERE ($kind IS NULL OR Kind = $kind) ORDER BY AddedAt DESC";
        cmd.Parameters.AddWithValue("$kind", (object?)kind ?? DBNull.Value);
        var list = new List<TrustedItem>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new TrustedItem(
                r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                DateTimeOffset.Parse(r.GetString(3), CultureInfo.InvariantCulture)));
        return (IReadOnlyList<TrustedItem>)list;
    }, ct);
}
