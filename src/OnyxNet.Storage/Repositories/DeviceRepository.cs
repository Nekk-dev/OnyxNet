using System.Globalization;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Storage.Repositories;

public sealed class DeviceRepository : IDeviceRepository
{
    private readonly Database _db;
    public DeviceRepository(Database db) => _db = db;

    public Task<IReadOnlyList<StoredDevice>> LoadAllAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT MacAddress, IpAddress, Hostname, Vendor, DeviceType, FirstSeen, LastSeen FROM Devices WHERE MacAddress IS NOT NULL";
        var list = new List<StoredDevice>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            Enum.TryParse<DeviceType>(r.IsDBNull(4) ? null : r.GetString(4), out var type);
            list.Add(new StoredDevice(
                r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), type,
                DateTimeOffset.Parse(r.GetString(5), CultureInfo.InvariantCulture), DateTimeOffset.Parse(r.GetString(6), CultureInfo.InvariantCulture)));
        }
        return (IReadOnlyList<StoredDevice>)list;
    }, ct);

    public Task UpsertAsync(StoredDevice d, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Devices(MacAddress, IpAddress, Hostname, Vendor, DeviceType, IsTrusted, FirstSeen, LastSeen)
            VALUES($mac, $ip, $host, $vendor, $type, 0, $first, $last)
            ON CONFLICT(MacAddress) WHERE MacAddress IS NOT NULL DO UPDATE SET
                IpAddress = excluded.IpAddress, Hostname = excluded.Hostname, Vendor = excluded.Vendor,
                DeviceType = excluded.DeviceType, LastSeen = excluded.LastSeen
            """;
        cmd.Parameters.AddWithValue("$mac", d.MacAddress);
        cmd.Parameters.AddWithValue("$ip", d.IpAddress);
        cmd.Parameters.AddWithValue("$host", (object?)d.Hostname ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$vendor", (object?)d.Vendor ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$type", d.Type.ToString());
        cmd.Parameters.AddWithValue("$first", d.FirstSeen.ToString("O"));
        cmd.Parameters.AddWithValue("$last", d.LastSeen.ToString("O"));
        cmd.ExecuteNonQuery();
    }, ct);

    public Task DeleteAsync(string macAddress, CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM Devices WHERE MacAddress = $mac";
        cmd.Parameters.AddWithValue("$mac", macAddress);
        cmd.ExecuteNonQuery();
    }, ct);

    public Task ClearAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM Devices";
        cmd.ExecuteNonQuery();
    }, ct);
}
