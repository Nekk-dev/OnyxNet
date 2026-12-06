using System.Globalization;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Storage.Repositories;

/// <summary>P2P Tracker sessions (GameSessions) and the endpoints observed in them. Everything stays on this computer.</summary>
public sealed class GameSessionRepository : IGameSessionRepository
{
    private readonly Database _db;
    public GameSessionRepository(Database db) => _db = db;

    private static string Stamp(DateTimeOffset t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset Parse(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    private static object Db(object? v) => v ?? DBNull.Value;

    public Task<long> InsertAsync(P2PSession s, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO GameSessions(GameName, ExecutablePath, StartedAt) VALUES($n, $p, $s) RETURNING Id";
        cmd.Parameters.AddWithValue("$n", s.Name);
        cmd.Parameters.AddWithValue("$p", Db(s.ExecutablePath));
        cmd.Parameters.AddWithValue("$s", Stamp(s.StartedAt));
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }, ct);

    public Task UpdateAsync(P2PSession s, IReadOnlyList<StoredEndpoint> endpoints, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE GameSessions SET EndedAt = $e, EndpointCount = $n, TcpEndpoints = $t, UdpEndpoints = $u, PossibleP2PEndpoints = $p,
                                        BytesDown = $d, BytesUp = $up, HasByteCounts = $h
                WHERE Id = $id
                """;
            cmd.Parameters.AddWithValue("$e", Db(s.EndedAt is null ? null : Stamp(s.EndedAt.Value)));
            cmd.Parameters.AddWithValue("$n", s.EndpointCount);
            cmd.Parameters.AddWithValue("$t", s.TcpEndpoints);
            cmd.Parameters.AddWithValue("$u", s.UdpEndpoints);
            cmd.Parameters.AddWithValue("$p", s.PossibleP2PEndpoints);
            cmd.Parameters.AddWithValue("$d", Db(s.HasByteCounts ? s.BytesDown : null));
            cmd.Parameters.AddWithValue("$up", Db(s.HasByteCounts ? s.BytesUp : null));
            cmd.Parameters.AddWithValue("$h", s.HasByteCounts ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", s.Id);
            cmd.ExecuteNonQuery();
        }
        using (var del = c.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM GameSessionEndpoints WHERE SessionId = $id";
            del.Parameters.AddWithValue("$id", s.Id);
            del.ExecuteNonQuery();
        }
        using (var ins = c.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO GameSessionEndpoints(SessionId, Protocol, RemoteAddress, RemotePort, FirstSeen, LastSeen, BytesDown, BytesUp, Classification, Confidence)
                VALUES($id, $proto, $addr, $port, $f, $l, $d, $u, $cls, $conf)
                """;
            var proto = ins.Parameters.Add("$proto", Microsoft.Data.Sqlite.SqliteType.Text);
            var addr = ins.Parameters.Add("$addr", Microsoft.Data.Sqlite.SqliteType.Text);
            var port = ins.Parameters.Add("$port", Microsoft.Data.Sqlite.SqliteType.Integer);
            var f = ins.Parameters.Add("$f", Microsoft.Data.Sqlite.SqliteType.Text);
            var l = ins.Parameters.Add("$l", Microsoft.Data.Sqlite.SqliteType.Text);
            var d = ins.Parameters.Add("$d", Microsoft.Data.Sqlite.SqliteType.Integer);
            var u = ins.Parameters.Add("$u", Microsoft.Data.Sqlite.SqliteType.Integer);
            var cls = ins.Parameters.Add("$cls", Microsoft.Data.Sqlite.SqliteType.Text);
            var conf = ins.Parameters.Add("$conf", Microsoft.Data.Sqlite.SqliteType.Integer);
            ins.Parameters.AddWithValue("$id", s.Id);
            foreach (var e in endpoints)
            {
                ct.ThrowIfCancellationRequested();
                proto.Value = e.Protocol; addr.Value = e.RemoteAddress; port.Value = e.RemotePort;
                f.Value = Stamp(e.FirstSeen); l.Value = Stamp(e.LastSeen);
                d.Value = e.BytesDown; u.Value = e.BytesUp; cls.Value = e.Classification; conf.Value = e.Confidence;
                ins.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }, ct);

    public Task<IReadOnlyList<P2PSession>> LoadAsync(int limit, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT Id, GameName, ExecutablePath, StartedAt, EndedAt, EndpointCount, TcpEndpoints, UdpEndpoints, PossibleP2PEndpoints,
                   BytesDown, BytesUp, HasByteCounts
            FROM GameSessions ORDER BY StartedAt DESC LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        var list = new List<P2PSession>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            ct.ThrowIfCancellationRequested();
            list.Add(new P2PSession(
                r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), Parse(r.GetString(3)),
                r.IsDBNull(4) ? null : Parse(r.GetString(4)),
                r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), r.GetInt32(8),
                r.IsDBNull(9) ? 0 : r.GetInt64(9), r.IsDBNull(10) ? 0 : r.GetInt64(10), r.GetInt32(11) != 0));
        }
        return (IReadOnlyList<P2PSession>)list;
    }, ct);

    public Task<IReadOnlyList<StoredEndpoint>> LoadEndpointsAsync(long sessionId, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT Protocol, RemoteAddress, RemotePort, FirstSeen, LastSeen, BytesDown, BytesUp, Classification, Confidence
            FROM GameSessionEndpoints WHERE SessionId = $id ORDER BY BytesDown + BytesUp DESC, LastSeen DESC
            """;
        cmd.Parameters.AddWithValue("$id", sessionId);
        var list = new List<StoredEndpoint>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new StoredEndpoint(r.GetString(0), r.GetString(1), r.GetInt32(2), Parse(r.GetString(3)), Parse(r.GetString(4)),
                r.GetInt64(5), r.GetInt64(6), r.GetString(7), r.GetInt32(8)));
        return (IReadOnlyList<StoredEndpoint>)list;
    }, ct);

    public Task DeleteAsync(long id, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM GameSessions WHERE Id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }, ct);

    public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM GameSessions WHERE StartedAt < $c";
        cmd.Parameters.AddWithValue("$c", Stamp(cutoff));
        return cmd.ExecuteNonQuery();
    }, ct);

    public Task ClearAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM GameSessions";
        cmd.ExecuteNonQuery();
    }, ct);
}
