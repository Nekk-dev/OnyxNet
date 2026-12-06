using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;
using OnyxNet.Network.Ports;
using OnyxNet.Storage;
using OnyxNet.Storage.Repositories;
using OnyxNet.Traffic;

namespace OnyxNet.Tests;

public class TrafficCalculatorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static InterfaceCounters Nic(string id, long rx, long tx, bool up = true, bool loopback = false) =>
        new(id, "Ethernet " + id, "desc", "Ethernet", up, loopback, rx, tx, 1_000_000_000);

    [Fact]
    public void First_reading_only_sets_a_baseline()
    {
        var calc = new TrafficCalculator(T0);
        Assert.Null(calc.Update([Nic("a", 1000, 500)], T0));
    }

    [Fact]
    public void Rate_is_bytes_per_elapsed_second()
    {
        var calc = new TrafficCalculator(T0);
        calc.Update([Nic("a", 1000, 500)], T0);
        var u = calc.Update([Nic("a", 3000, 800)], T0.AddSeconds(2))!;

        Assert.Equal(1000, u.Snapshot.DownloadBytesPerSecond, 3);
        Assert.Equal(150, u.Snapshot.UploadBytesPerSecond, 3);
        Assert.Equal(2000, u.Snapshot.SessionBytesDown);
        Assert.Equal(300, u.Snapshot.SessionBytesUp);
        var delta = Assert.Single(u.Deltas);
        Assert.Equal((2000, 300), (delta.BytesDown, delta.BytesUp));
    }

    [Fact]
    public void Loopback_and_down_adapters_are_ignored_and_totals_are_summed()
    {
        var calc = new TrafficCalculator(T0);
        InterfaceCounters[] first = [Nic("a", 0, 0), Nic("b", 0, 0), Nic("lo", 0, 0, loopback: true), Nic("down", 0, 0, up: false)];
        InterfaceCounters[] second = [Nic("a", 100, 0), Nic("b", 300, 0), Nic("lo", 999999, 999999, loopback: true), Nic("down", 5, 5, up: false)];
        calc.Update(first, T0);
        var u = calc.Update(second, T0.AddSeconds(1))!;

        Assert.Equal(2, u.Snapshot.Adapters.Count);
        Assert.Equal(400, u.Snapshot.DownloadBytesPerSecond, 3);
    }

    [Fact]
    public void Counter_reset_does_not_produce_a_spike_or_negative_rate()
    {
        var calc = new TrafficCalculator(T0);
        calc.Update([Nic("a", 1_000_000, 1_000_000)], T0);
        var u = calc.Update([Nic("a", 10, 10)], T0.AddSeconds(1))!; // adapter was reset

        Assert.Equal(0, u.Snapshot.DownloadBytesPerSecond);
        Assert.Empty(u.Deltas);
        // and measuring resumes from the new baseline
        var next = calc.Update([Nic("a", 510, 10)], T0.AddSeconds(2))!;
        Assert.Equal(500, next.Snapshot.DownloadBytesPerSecond, 3);
    }

    [Fact]
    public void Long_gap_such_as_sleep_is_not_turned_into_a_rate()
    {
        var calc = new TrafficCalculator(T0);
        calc.Update([Nic("a", 0, 0)], T0);
        var u = calc.Update([Nic("a", 500_000_000, 0)], T0.AddMinutes(30))!;

        Assert.Equal(0, u.Snapshot.DownloadBytesPerSecond);
        Assert.Empty(u.Deltas);
        Assert.Equal(0, u.Snapshot.SessionBytesDown);
    }

    [Fact]
    public void Session_total_does_not_shrink_when_an_adapter_disappears()
    {
        var calc = new TrafficCalculator(T0);
        calc.Update([Nic("a", 0, 0), Nic("b", 0, 0)], T0);
        var u1 = calc.Update([Nic("a", 100, 0), Nic("b", 200, 0)], T0.AddSeconds(1))!;
        Assert.Equal(300, u1.Snapshot.SessionBytesDown);

        var u2 = calc.Update([Nic("a", 150, 0)], T0.AddSeconds(2))!; // b is gone
        Assert.Equal(350, u2.Snapshot.SessionBytesDown);
    }

    [Fact]
    public void No_active_adapter_yields_no_snapshot()
        => Assert.Null(new TrafficCalculator(T0).Update([Nic("lo", 1, 1, loopback: true)], T0));
}

public class TrafficMonitorTests
{
    private sealed class FakeReader : IInterfaceCounterReader
    {
        public long Rx, Tx;
        public bool Throw;
        public IReadOnlyList<InterfaceCounters> Read() =>
            Throw ? throw new InvalidOperationException("boom")
                  : [new InterfaceCounters("a", "Ethernet", "d", "Ethernet", true, false, Rx, Tx, null)];
    }

    private sealed class FakeSettings : ISettingsStore
    {
        public Dictionary<string, string> Values = new();
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task SetAsync(string key, string value, CancellationToken ct = default) { Values[key] = value; return Task.CompletedTask; }
    }

    private sealed class FakeRepo : ITrafficRepository
    {
        public List<TrafficBucket> Saved = [];
        public List<DateTimeOffset> Cutoffs = [];
        public Task AddAsync(IReadOnlyList<TrafficBucket> buckets, CancellationToken ct = default) { Saved.AddRange(buckets); return Task.CompletedTask; }
        public Task<IReadOnlyList<TrafficPoint>> GetMinutesAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TrafficPoint>>([]);
        public Task<IReadOnlyList<AdapterTrafficTotal>> GetAdapterTotalsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AdapterTrafficTotal>>([]);
        public Task<IReadOnlyList<ProcessTrafficTotal>> GetProcessTotalsAsync(DateTimeOffset from, DateTimeOffset to, int top, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ProcessTrafficTotal>>([]);
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default) { Cutoffs.Add(cutoff); return Task.FromResult(0); }
        public Task ClearAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 12, 0, 10, TimeSpan.Zero);

    [Fact]
    public async Task Finished_minutes_are_saved_and_the_open_minute_stays_in_memory()
    {
        var reader = new FakeReader();
        var repo = new FakeRepo();
        var svc = new TrafficMonitorService(reader, repo, new FakeSettings(), NullLogger<TrafficMonitorService>.Instance);

        await svc.SampleAsync(T0, default);                       // baseline
        reader.Rx = 1000; await svc.SampleAsync(T0.AddSeconds(1), default);
        reader.Rx = 3000; await svc.SampleAsync(T0.AddSeconds(2), default);
        Assert.Empty(repo.Saved);                                 // 12:00 is still open

        reader.Rx = 3500; await svc.SampleAsync(T0.AddSeconds(55), default); // gap > 10 s: ignored
        reader.Rx = 3600; await svc.SampleAsync(T0.AddSeconds(56), default); // 12:01 starts
        var saved = Assert.Single(repo.Saved);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero), saved.MinuteStart);
        Assert.Equal(3000, saved.BytesDown);
        Assert.Equal("Ethernet", saved.AdapterName);

        await svc.FlushAsync();
        Assert.Equal(2, repo.Saved.Count);
        Assert.Equal(100, repo.Saved[1].BytesDown);
    }

    [Fact]
    public async Task Recent_rates_are_capped_and_snapshot_is_published()
    {
        var reader = new FakeReader();
        var svc = new TrafficMonitorService(reader, new FakeRepo(), new FakeSettings(), NullLogger<TrafficMonitorService>.Instance);
        TrafficSnapshot? seen = null;
        svc.SnapshotUpdated += (_, s) => seen = s;

        await svc.SampleAsync(T0, default);
        for (var i = 1; i <= TrafficMonitorService.HistorySeconds + 20; i++)
        {
            reader.Rx += 10;
            await svc.SampleAsync(T0.AddSeconds(i), default);
        }

        Assert.Equal(TrafficMonitorService.HistorySeconds, svc.RecentRates.Count);
        Assert.Equal(10, seen!.DownloadBytesPerSecond, 3);
        Assert.Same(seen, svc.Latest);
    }

    [Fact]
    public async Task Reader_failure_is_reported_as_unavailable_not_as_zero_traffic()
    {
        var reader = new FakeReader { Throw = true };
        var svc = new TrafficMonitorService(reader, new FakeRepo(), new FakeSettings(), NullLogger<TrafficMonitorService>.Instance);
        await svc.SampleAsync(T0, default);

        Assert.False(svc.Latest!.Available);
        Assert.Contains("boom", svc.Latest.Error);
    }

    [Fact]
    public async Task Old_history_is_pruned_using_the_retention_setting()
    {
        var reader = new FakeReader();
        var repo = new FakeRepo();
        var settings = new FakeSettings();
        settings.Values[SettingKeys.TrafficRetentionDays] = "7";
        var svc = new TrafficMonitorService(reader, repo, settings, NullLogger<TrafficMonitorService>.Instance);

        await svc.SampleAsync(T0, default);
        reader.Rx = 10; await svc.SampleAsync(T0.AddSeconds(1), default);

        var cutoff = Assert.Single(repo.Cutoffs);
        Assert.Equal(T0.AddSeconds(1).AddDays(-7), cutoff);
    }
}

public class TrafficRepositoryTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"onyxnet-traffic-{Guid.NewGuid():N}.db");
    private readonly TrafficRepository _repo;

    public TrafficRepositoryTests()
    {
        var db = new Database(_path, NullLogger<Database>.Instance);
        db.Initialize();
        _repo = new TrafficRepository(db);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) File.Delete(f);
    }

    private static readonly DateTimeOffset M = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Buckets_of_the_same_minute_and_adapter_are_added_together()
    {
        await _repo.AddAsync([new TrafficBucket(M, "a", 100, 10, "Wi-Fi")]);
        await _repo.AddAsync([new TrafficBucket(M.AddSeconds(30), "a", 50, 5, "Wi-Fi")]); // same minute
        await _repo.AddAsync([new TrafficBucket(M.AddMinutes(1), "a", 7, 1, "Wi-Fi")]);

        var minutes = await _repo.GetMinutesAsync(M, M.AddMinutes(5));
        Assert.Equal(2, minutes.Count);
        Assert.Equal((150, 15), (minutes[0].BytesDown, minutes[0].BytesUp));
        Assert.Equal((7, 1), (minutes[1].BytesDown, minutes[1].BytesUp));
    }

    [Fact]
    public async Task Adapter_totals_use_the_stored_adapter_name_and_sort_by_volume()
    {
        await _repo.AddAsync([new TrafficBucket(M, "a", 100, 0, "Wi-Fi"), new TrafficBucket(M, "b", 5000, 0, "Ethernet")]);
        var totals = await _repo.GetAdapterTotalsAsync(M, M.AddHours(1));

        Assert.Equal(["Ethernet", "Wi-Fi"], totals.Select(t => t.Name));
        Assert.Equal(5000, totals[0].BytesDown);
    }

    [Fact]
    public async Task Retention_deletes_only_old_rows_and_clear_deletes_everything()
    {
        await _repo.AddAsync([new TrafficBucket(M.AddDays(-40), "a", 1, 1), new TrafficBucket(M, "a", 2, 2)]);

        Assert.Equal(1, await _repo.DeleteOlderThanAsync(M.AddDays(-30)));
        Assert.Single(await _repo.GetMinutesAsync(M.AddDays(-100), M.AddDays(1)));

        await _repo.ClearAsync();
        Assert.Empty(await _repo.GetMinutesAsync(M.AddDays(-100), M.AddDays(1)));
    }

    [Fact]
    public async Task Range_query_includes_the_boundaries_and_excludes_outside_rows()
    {
        await _repo.AddAsync([new TrafficBucket(M, "a", 1, 1), new TrafficBucket(M.AddMinutes(10), "a", 2, 2), new TrafficBucket(M.AddMinutes(11), "a", 4, 4)]);
        var rows = await _repo.GetMinutesAsync(M, M.AddMinutes(10));
        Assert.Equal(2, rows.Count);
    }
}

public class TrafficAggregatorTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    [Fact]
    public void Hourly_layout_has_24_periods_ending_with_the_current_hour_and_marks_gaps()
    {
        var now = new DateTimeOffset(2026, 12, 6, 14, 30, 0, TimeSpan.Zero);
        TrafficPoint[] points =
        [
            new(new DateTimeOffset(2026, 12, 6, 14, 5, 0, TimeSpan.Zero), 100, 10),
            new(new DateTimeOffset(2026, 12, 6, 14, 6, 0, TimeSpan.Zero), 50, 5),
            new(new DateTimeOffset(2026, 12, 6, 12, 59, 0, TimeSpan.Zero), 7, 1),
        ];
        var periods = TrafficAggregator.Aggregate(points, TrafficRange.Last24Hours, now, Utc);

        Assert.Equal(24, periods.Count);
        Assert.Equal(new DateTime(2026, 12, 6, 14, 0, 0), periods[^1].LocalStart);
        Assert.Equal((150, 15), (periods[^1].BytesDown, periods[^1].BytesUp));
        Assert.Equal(7, periods[^3].BytesDown);
        Assert.Null(periods[^2].BytesDown);   // nothing recorded at 13:00
        Assert.Null(periods[0].BytesUp);
    }

    [Fact]
    public void Days_are_grouped_by_local_time_not_utc()
    {
        var tz = TimeZoneInfo.CreateCustomTimeZone("test+5:30", TimeSpan.FromHours(5.5), "t", "t");
        var now = new DateTimeOffset(2026, 12, 6, 20, 0, 0, TimeSpan.Zero);   // 01:30 local on 7 Dec
        // 19:00 UTC on 6 Dec is 00:30 local on 7 Dec; 17:00 UTC is 22:30 local on 6 Dec.
        TrafficPoint[] points = [new(new DateTimeOffset(2026, 12, 6, 19, 0, 0, TimeSpan.Zero), 10, 0), new(new DateTimeOffset(2026, 12, 6, 17, 0, 0, TimeSpan.Zero), 3, 0)];
        var periods = TrafficAggregator.Aggregate(points, TrafficRange.Last7Days, now, tz);

        Assert.Equal(7, periods.Count);
        Assert.Equal(new DateTime(2026, 12, 7), periods[^1].LocalStart);
        Assert.Equal(10, periods[^1].BytesDown);
        Assert.Equal(3, periods[^2].BytesDown);
    }

    [Theory]
    [InlineData(TrafficRange.LastHour, 60)]
    [InlineData(TrafficRange.Last24Hours, 24)]
    [InlineData(TrafficRange.Last7Days, 7)]
    [InlineData(TrafficRange.Last30Days, 30)]
    public void Window_start_matches_the_first_period(TrafficRange range, int count)
    {
        var now = new DateTimeOffset(2026, 12, 6, 14, 30, 45, TimeSpan.Zero);
        var periods = TrafficAggregator.Aggregate([], range, now, Utc);
        Assert.Equal(count, periods.Count);
        Assert.Equal(periods[0].LocalStart, TrafficAggregator.WindowStart(range, now, Utc).UtcDateTime);
    }
}

public class ByteFormatTests
{
    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1024, "1.00 KB")]
    [InlineData(1536 * 1024, "1.50 MB")]
    public void Sizes_use_binary_units(long bytes, string expected)
        => Assert.Equal(expected, ByteFormat.Size(bytes).Replace(',', '.'));

    [Fact]
    public void Negative_and_nan_rates_are_shown_as_zero()
    {
        Assert.Equal("0 B/s", ByteFormat.Rate(-5));
        Assert.Equal("0 B/s", ByteFormat.Rate(double.NaN));
    }

    [Theory]
    [InlineData(null, "Unknown")]
    [InlineData(0L, "Unknown")]
    public void Unknown_link_speed_is_not_invented(long? bits, string expected)
        => Assert.Equal(expected, ByteFormat.LinkSpeed(bits));
}

public class PublicScanTargetTests
{
    [Fact]
    public void Public_addresses_are_accepted_only_with_explicit_permission_flag()
    {
        Assert.False(SubnetCalculator.TryParseTargets("109.164.53.163", out _, out var refusal));
        Assert.Contains("explicit confirmation", refusal);

        Assert.True(SubnetCalculator.TryParseTargets("109.164.53.163", out var hosts, out var error, allowPublic: true), error);
        Assert.Equal(IPAddress.Parse("109.164.53.163"), Assert.Single(hosts));
    }

    [Theory]
    [InlineData("0.0.0.1")]
    [InlineData("224.0.0.1")]
    [InlineData("239.255.255.250")]
    [InlineData("255.255.255.255")]
    public void Multicast_broadcast_and_reserved_space_is_never_scannable(string ip)
        => Assert.False(SubnetCalculator.TryParseTargets(ip, out _, out _, allowPublic: true));

    [Fact]
    public void Scans_that_include_public_addresses_are_limited_to_256_hosts()
    {
        Assert.True(SubnetCalculator.TryParseTargets("8.8.8.0/24", out var ok, out _, allowPublic: true));
        Assert.Equal(254, ok.Count);   // network and broadcast address excluded
        Assert.False(SubnetCalculator.TryParseTargets("8.8.8.0/23", out _, out var error, allowPublic: true));
        Assert.Contains("256", error);
    }

    [Fact]
    public async Task Scanner_refuses_public_targets_unless_the_caller_allows_them()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            new PortScanner().ScanAsync([IPAddress.Parse("203.0.113.5")], [80], TimeSpan.FromSeconds(1), 4, null, CancellationToken.None));

        // Allowed, but with a cancelled token nothing is sent on the network.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var summary = await new PortScanner().ScanAsync([IPAddress.Parse("203.0.113.5")], [80], TimeSpan.FromSeconds(1), 4, null, cts.Token, allowPublicTargets: true);
        Assert.True(summary.Cancelled);
    }

    [Fact]
    public async Task Scanner_never_allows_multicast_even_with_the_flag()
        => await Assert.ThrowsAsync<ArgumentException>(() =>
            new PortScanner().ScanAsync([IPAddress.Parse("224.0.0.1")], [80], TimeSpan.FromSeconds(1), 4, null, CancellationToken.None, allowPublicTargets: true));
}
