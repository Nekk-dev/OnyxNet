using System.Globalization;
using Microsoft.Data.Sqlite;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Storage.Repositories;

public sealed class SecurityAlertRepository : ISecurityAlertRepository
{
    private readonly Database _db;
    public SecurityAlertRepository(Database db) => _db = db;

    private static string Stamp(DateTimeOffset t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static object Db(object? v) => v ?? DBNull.Value;

    public Task<long> InsertAsync(SecurityFinding f, DateTimeOffset now, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO SecurityAlerts(Timestamp, LastSeen, Category, RiskLevel, ProcessName, Pid, RemoteAddress, RemotePort, Protocol,
                                       Reason, RecommendedAction, Status, AlertKey, RuleId, Title, Evidence, ExecutablePath, ConnectionKey, DeviceKey, TrustKey)
            VALUES($ts, $ts, $cat, $risk, $proc, $pid, $ra, $rp, $proto, $why, $rec, 'New', $key, $rule, $title, $ev, $path, $ck, $dk, $tk)
            ON CONFLICT(AlertKey) WHERE AlertKey IS NOT NULL DO UPDATE SET LastSeen = excluded.LastSeen
            RETURNING Id
            """;
        cmd.Parameters.AddWithValue("$ts", Stamp(now));
        cmd.Parameters.AddWithValue("$cat", f.Category);
        cmd.Parameters.AddWithValue("$risk", f.Risk.ToString());
        cmd.Parameters.AddWithValue("$proc", Db(f.ProcessName));
        cmd.Parameters.AddWithValue("$pid", Db(f.Pid));
        cmd.Parameters.AddWithValue("$ra", Db(f.RemoteAddress));
        cmd.Parameters.AddWithValue("$rp", Db(f.RemotePort));
        cmd.Parameters.AddWithValue("$proto", Db(f.Protocol));
        cmd.Parameters.AddWithValue("$why", f.Why);
        cmd.Parameters.AddWithValue("$rec", f.Recommendation);
        cmd.Parameters.AddWithValue("$key", f.Key);
        cmd.Parameters.AddWithValue("$rule", f.RuleId);
        cmd.Parameters.AddWithValue("$title", f.Title);
        cmd.Parameters.AddWithValue("$ev", f.Evidence);
        cmd.Parameters.AddWithValue("$path", Db(f.ExecutablePath));
        cmd.Parameters.AddWithValue("$ck", Db(f.ConnectionKey));
        cmd.Parameters.AddWithValue("$dk", Db(f.DeviceKey));
        cmd.Parameters.AddWithValue("$tk", Db(f.TrustKey));
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }, ct);

    public Task TouchAsync(long id, DateTimeOffset lastSeen, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE SecurityAlerts SET LastSeen = $t WHERE Id = $id";
        cmd.Parameters.AddWithValue("$t", Stamp(lastSeen));
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }, ct);

    public Task SetStatusAsync(long id, AlertStatus status, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE SecurityAlerts SET Status = $s WHERE Id = $id";
        cmd.Parameters.AddWithValue("$s", status.ToString());
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }, ct);

    public Task<IReadOnlyList<SecurityAlert>> LoadAsync(DateTimeOffset since, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Timestamp, LastSeen, Category, RiskLevel, ProcessName, Pid, RemoteAddress, RemotePort, Protocol, Reason, RecommendedAction,
                   Status, AlertKey, RuleId, Title, Evidence, ExecutablePath, ConnectionKey, DeviceKey, TrustKey
            FROM SecurityAlerts WHERE AlertKey IS NOT NULL AND LastSeen >= $since ORDER BY LastSeen DESC LIMIT 1000
            """;
        cmd.Parameters.AddWithValue("$since", Stamp(since));
        var list = new List<SecurityAlert>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
            var finding = new SecurityFinding(
                r.GetString(13), r.GetString(14),
                Enum.TryParse<RiskLevel>(r.GetString(4), out var risk) ? risk : RiskLevel.Low,
                r.GetString(3), r.GetString(15), r.GetString(10), S(16) ?? "", S(11) ?? "",
                S(5), r.IsDBNull(6) ? null : r.GetInt32(6), S(17), S(7), r.IsDBNull(8) ? null : r.GetInt32(8), S(9), S(18), S(19), S(20));
            list.Add(new SecurityAlert(
                r.GetInt64(0), finding,
                DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture),
                DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture),
                Enum.TryParse<AlertStatus>(r.GetString(12), out var st) ? st : AlertStatus.New,
                false));
        }
        return (IReadOnlyList<SecurityAlert>)list;
    }, ct);

    public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM SecurityAlerts WHERE COALESCE(LastSeen, Timestamp) < $t";
        cmd.Parameters.AddWithValue("$t", Stamp(cutoff));
        return cmd.ExecuteNonQuery();
    }, ct);

    public Task ClearAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM SecurityAlerts";
        cmd.ExecuteNonQuery();
    }, ct);
}
