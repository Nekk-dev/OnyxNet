using System.Globalization;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Storage.Repositories;

/// <summary>Per-minute byte totals per adapter in the TrafficStats table. Scope is always "adapter" and the data is measured.</summary>
public sealed class TrafficRepository : ITrafficRepository
{
    public const string AdapterScope = "adapter";
    public const string MeasuredAccuracy = "measured";
    public const string ProcessScope = "process";
    public const string ProcessAccuracy = "measured (ETW, per process)";

    private readonly Database _db;
    public TrafficRepository(Database db) => _db = db;

    private static string Stamp(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:00'Z'", CultureInfo.InvariantCulture);

    public Task AddAsync(IReadOnlyList<TrafficBucket> buckets, CancellationToken ct = default) => Task.Run(() =>
    {
        if (buckets.Count == 0) return;
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO TrafficStats(BucketStart, Scope, ScopeKey, BytesDown, BytesUp, Accuracy)
            VALUES($t, $scope, $key, $down, $up, $acc)
            ON CONFLICT(BucketStart, Scope, ScopeKey)
            DO UPDATE SET BytesDown = BytesDown + excluded.BytesDown, BytesUp = BytesUp + excluded.BytesUp
            """;
        using var names = c.CreateCommand();
        names.Transaction = tx;
        names.CommandText = """
            INSERT INTO NetworkAdapters(Id, Name, FirstSeen, LastSeen) VALUES($id, $name, $now, $now)
            ON CONFLICT(Id) DO UPDATE SET Name = excluded.Name, LastSeen = excluded.LastSeen
            """;
        var nid = names.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Text);
        var nname = names.Parameters.Add("$name", Microsoft.Data.Sqlite.SqliteType.Text);
        names.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        var t = cmd.Parameters.Add("$t", Microsoft.Data.Sqlite.SqliteType.Text);
        var key = cmd.Parameters.Add("$key", Microsoft.Data.Sqlite.SqliteType.Text);
        var down = cmd.Parameters.Add("$down", Microsoft.Data.Sqlite.SqliteType.Integer);
        var up = cmd.Parameters.Add("$up", Microsoft.Data.Sqlite.SqliteType.Integer);
        var scope = cmd.Parameters.Add("$scope", Microsoft.Data.Sqlite.SqliteType.Text);
        var acc = cmd.Parameters.Add("$acc", Microsoft.Data.Sqlite.SqliteType.Text);
        foreach (var b in buckets)
        {
            ct.ThrowIfCancellationRequested();
            scope.Value = b.Scope;
            acc.Value = b.Scope == ProcessScope ? ProcessAccuracy : MeasuredAccuracy;
            t.Value = Stamp(b.MinuteStart);
            key.Value = b.AdapterId;
            down.Value = b.BytesDown;
            up.Value = b.BytesUp;
            cmd.ExecuteNonQuery();
            if (b.AdapterName is not null && b.Scope == AdapterScope)
            {
                nid.Value = b.AdapterId;
                nname.Value = b.AdapterName;
                names.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }, ct);

    public Task<IReadOnlyList<TrafficPoint>> GetMinutesAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT BucketStart, SUM(BytesDown), SUM(BytesUp) FROM TrafficStats
            WHERE Scope = $scope AND BucketStart >= $from AND BucketStart <= $to
            GROUP BY BucketStart ORDER BY BucketStart
            """;
        cmd.Parameters.AddWithValue("$scope", AdapterScope);
        cmd.Parameters.AddWithValue("$from", Stamp(from));
        cmd.Parameters.AddWithValue("$to", Stamp(to));
        var list = new List<TrafficPoint>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new TrafficPoint(DateTimeOffset.Parse(r.GetString(0), CultureInfo.InvariantCulture), r.GetInt64(1), r.GetInt64(2)));
        return (IReadOnlyList<TrafficPoint>)list;
    }, ct);

    public Task<IReadOnlyList<AdapterTrafficTotal>> GetAdapterTotalsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        // Name comes from the adapter table when known, otherwise the stored id is shown.
        cmd.CommandText = """
            SELECT t.ScopeKey, COALESCE(a.Name, t.ScopeKey), SUM(t.BytesDown), SUM(t.BytesUp)
            FROM TrafficStats t LEFT JOIN NetworkAdapters a ON a.Id = t.ScopeKey
            WHERE t.Scope = $scope AND t.BucketStart >= $from AND t.BucketStart <= $to
            GROUP BY t.ScopeKey ORDER BY SUM(t.BytesDown) + SUM(t.BytesUp) DESC
            """;
        cmd.Parameters.AddWithValue("$scope", AdapterScope);
        cmd.Parameters.AddWithValue("$from", Stamp(from));
        cmd.Parameters.AddWithValue("$to", Stamp(to));
        var list = new List<AdapterTrafficTotal>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new AdapterTrafficTotal(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3)));
        return (IReadOnlyList<AdapterTrafficTotal>)list;
    }, ct);

    public Task<IReadOnlyList<ProcessTrafficTotal>> GetProcessTotalsAsync(DateTimeOffset from, DateTimeOffset to, int top, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT ScopeKey, SUM(BytesDown), SUM(BytesUp) FROM TrafficStats
            WHERE Scope = $scope AND BucketStart >= $from AND BucketStart <= $to
            GROUP BY ScopeKey ORDER BY SUM(BytesDown) + SUM(BytesUp) DESC LIMIT $top
            """;
        cmd.Parameters.AddWithValue("$scope", ProcessScope);
        cmd.Parameters.AddWithValue("$from", Stamp(from));
        cmd.Parameters.AddWithValue("$to", Stamp(to));
        cmd.Parameters.AddWithValue("$top", top);
        var list = new List<ProcessTrafficTotal>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new ProcessTrafficTotal(r.GetString(0), r.GetInt64(1), r.GetInt64(2)));
        return (IReadOnlyList<ProcessTrafficTotal>)list;
    }, ct);

    public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM TrafficStats WHERE BucketStart < $cutoff";
        cmd.Parameters.AddWithValue("$cutoff", Stamp(cutoff));
        return cmd.ExecuteNonQuery();
    }, ct);

    public Task ClearAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM TrafficStats";
        cmd.ExecuteNonQuery();
    }, ct);
}
