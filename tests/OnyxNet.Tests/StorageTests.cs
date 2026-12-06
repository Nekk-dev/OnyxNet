using Microsoft.Extensions.Logging.Abstractions;
using OnyxNet.Core.Interfaces;
using OnyxNet.Storage;
using OnyxNet.Storage.Repositories;

namespace OnyxNet.Tests;

public sealed class StorageTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"onyxnet-test-{Guid.NewGuid():N}.db");
    private readonly Database _db;

    public StorageTests()
    {
        _db = new Database(_path, NullLogger<Database>.Instance);
        _db.Initialize();
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) File.Delete(f);
    }

    [Fact]
    public void Migration_creates_all_required_tables_and_is_idempotent()
    {
        Assert.Equal(3, _db.Initialize());
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
        var tables = new List<string>();
        using (var r = cmd.ExecuteReader()) while (r.Read()) tables.Add(r.GetString(0));

        foreach (var t in new[] { "Processes", "Connections", "Devices", "Ports", "SecurityAlerts", "TrustedItems", "TrafficStats", "NetworkAdapters", "GameSessions", "AppSettings" })
            Assert.Contains(t, tables);
    }

    [Fact]
    public void Indexes_exist_for_frequent_queries()
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name LIKE 'IX_%'";
        Assert.True(Convert.ToInt32(cmd.ExecuteScalar()) >= 8);
    }

    [Fact]
    public async Task Settings_round_trip_and_overwrite()
    {
        var s = new SettingsStore(_db);
        Assert.Null(await s.GetAsync("k"));
        await s.SetAsync("k", "1");
        await s.SetAsync("k", "2");
        Assert.Equal("2", await s.GetAsync("k"));
    }

    [Fact]
    public async Task Trusted_items_are_case_insensitive_and_removable()
    {
        var s = new TrustedItemStore(_db);
        await s.AddAsync(TrustedKinds.Process, @"C:\Program Files\App\App.exe", "added from test");
        Assert.True(await s.IsTrustedAsync(TrustedKinds.Process, @"c:\program files\app\app.exe"));
        Assert.False(await s.IsTrustedAsync(TrustedKinds.Device, @"c:\program files\app\app.exe"));
        Assert.Single(await s.ListAsync(TrustedKinds.Process));
        await s.RemoveAsync(TrustedKinds.Process, @"C:\PROGRAM FILES\APP\APP.EXE");
        Assert.Empty(await s.ListAsync());
    }
}
