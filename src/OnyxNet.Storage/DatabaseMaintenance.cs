using OnyxNet.Core.Interfaces;

namespace OnyxNet.Storage;

public sealed class DatabaseMaintenance : IDatabaseMaintenance
{
    private readonly Database _db;
    public DatabaseMaintenance(Database db) => _db = db;

    public long SizeBytes => FileSize(_db.Path) + FileSize(_db.Path + "-wal");

    private static long FileSize(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    public Task<(long Before, long After)> CompactAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        var before = SizeBytes;
        using var c = _db.Open();
        using (var cp = c.CreateCommand()) { cp.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);"; cp.ExecuteNonQuery(); }
        using (var v = c.CreateCommand()) { v.CommandText = "VACUUM;"; v.ExecuteNonQuery(); }
        using (var cp = c.CreateCommand()) { cp.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);"; cp.ExecuteNonQuery(); }
        return (before, SizeBytes);
    }, ct);
}
