using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;
using OnyxNet.Network.Optimizer;

namespace OnyxNet.Tests;

public class LatencyStatsTests
{
    private static readonly PingTarget Target = new("t", "Target", "192.0.2.1", false);

    [Fact]
    public void Loss_min_avg_max_and_jitter_are_computed_from_replies()
    {
        var r = LatencyStats.From(Target, [10, 20, null, 10, 30]);
        Assert.Equal(5, r.Sent);
        Assert.Equal(4, r.Received);
        Assert.Equal(20.0, r.LossPercent);
        Assert.Equal(10, r.MinMs);
        Assert.Equal(30, r.MaxMs);
        Assert.Equal(17.5, r.AvgMs);
        Assert.Equal((10 + 10 + 20) / 3.0, r.JitterMs!.Value, 6); // |20-10|, |10-20|, |30-10|
    }

    [Fact]
    public void No_replies_is_total_loss_without_invented_times()
    {
        var r = LatencyStats.From(Target, [null, null, null]);
        Assert.Equal(100, r.LossPercent);
        Assert.Null(r.AvgMs);
        Assert.Null(r.JitterMs);
    }

    [Fact]
    public void Median_handles_odd_even_and_empty()
    {
        Assert.Equal(3, LatencyStats.Median([5, 1, 3]));
        Assert.Equal(2.5, LatencyStats.Median([1, 2, 3, 4]));
        Assert.Null(LatencyStats.Median([]));
    }
}

public class DnsWireTests
{
    [Fact]
    public void Query_has_the_expected_layout_and_only_matching_responses_are_accepted()
    {
        var q = DnsWire.BuildQuery(0x1234, "www.example.com");
        Assert.Equal(0x12, q[0]);
        Assert.Equal(0x34, q[1]);
        Assert.Equal(3, q[12]); // length of "www"
        Assert.False(DnsWire.IsResponseTo(q, 0x1234, out _)); // a query is not a response

        var response = (byte[])q.Clone();
        response[2] |= 0x80; // QR bit
        Assert.True(DnsWire.IsResponseTo(response, 0x1234, out var rcode));
        Assert.Equal(0, rcode);
        Assert.False(DnsWire.IsResponseTo(response, 0x9999, out _));
        Assert.False(DnsWire.IsResponseTo(new byte[5], 0x1234, out _));
    }

    [Fact]
    public void Invalid_names_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => DnsWire.BuildQuery(1, "a..b"));
    }
}

public class DiagnosticsAdvisorTests
{
    private static LatencyResult L(string id, bool gateway, double loss, double avg = 10, double jitter = 2) =>
        new(new PingTarget(id, id, "192.0.2.1", gateway), 20, (int)Math.Round(20 - loss / 5), avg, avg, avg, jitter, loss, null);

    [Fact]
    public void Loss_to_the_router_is_blamed_on_the_local_link_not_the_provider()
    {
        var f = DiagnosticsAdvisor.Advise([L("gw", true, 10), L("a", false, 10), L("b", false, 10)], [], "Wireless80211");
        Assert.Contains(f, s => s.Contains("between this PC and your router") && s.Contains("Wi-Fi"));
        Assert.DoesNotContain(f, s => s.Contains("beyond your router"));
    }

    [Fact]
    public void Loss_only_beyond_the_router_is_blamed_on_the_line_and_says_pc_settings_will_not_help()
    {
        var f = DiagnosticsAdvisor.Advise([L("gw", true, 0), L("a", false, 5), L("b", false, 5)], [], "Ethernet");
        Assert.Contains(f, s => s.Contains("beyond your router") && s.Contains("will not fix"));
    }

    [Fact]
    public void A_clean_result_does_not_pretend_to_know_the_cause_of_lag()
    {
        var f = DiagnosticsAdvisor.Advise([L("gw", true, 0, 1), L("a", false, 0), L("b", false, 0)], [], "Ethernet");
        Assert.Contains(f, s => s.StartsWith("No packet loss was measured"));
    }

    [Fact]
    public void Faster_dns_is_reported_only_when_the_gain_is_meaningful_and_marked_as_not_ping()
    {
        var slow = new DnsTimingResult("Current: 10.0.0.1", "10.0.0.1", true, 6, 5, 40, null);
        var fast = new DnsTimingResult("Cloudflare 1.1.1.1", "1.1.1.1", false, 6, 5, 8, null);
        var f = DiagnosticsAdvisor.Advise([L("gw", true, 0), L("a", false, 0)], [slow, fast], "Ethernet");
        Assert.Contains(f, s => s.Contains("32 ms faster") && s.Contains("not game ping"));

        var close = fast with { MedianMs = 35 };
        Assert.DoesNotContain(DiagnosticsAdvisor.Advise([L("gw", true, 0), L("a", false, 0)], [slow, close], "Ethernet"), s => s.Contains("faster"));
    }
}

public class NetworkDiagnosticsTests
{
    private sealed class Adapters(AdapterInfo? a) : IAdapterProvider
    {
        public IReadOnlyList<AdapterInfo> GetAdapters() => a is null ? [] : [a];
    }

    private sealed class Pinger(Func<IPAddress, int, double?> f) : IPinger
    {
        private readonly Dictionary<string, int> _n = new();
        public Task<double?> PingAsync(IPAddress address, int timeoutMs, CancellationToken ct)
        {
            lock (_n) { _n[address.ToString()] = _n.GetValueOrDefault(address.ToString()) + 1; return Task.FromResult(f(address, _n[address.ToString()])); }
        }
    }

    private sealed class Dns(Func<IPAddress, double?> f) : IDnsTransport
    {
        public Task<double?> QueryAsync(IPAddress server, byte[] query, ushort id, int timeoutMs, CancellationToken ct) => Task.FromResult(f(server));
    }

    private static AdapterInfo Adapter(string dns = "192.168.1.1") => new("{A}", "Ethernet", "Test NIC", "Ethernet", true, false, null,
        [new AdapterAddress(IPAddress.Parse("192.168.1.20"), 24)], ["192.168.1.1"], [dns], 1_000_000_000, 7);

    [Fact]
    public async Task Run_measures_router_internet_and_dns_with_the_expected_counts()
    {
        var pinger = new Pinger((ip, n) => ip.ToString() switch
        {
            "192.168.1.1" => 1.0,
            "1.1.1.1" => n % 4 == 0 ? null : 12.0,  // 25 % loss
            _ => 15.0,
        });
        var dns = new Dns(ip => ip.ToString() == "192.168.1.1" ? 30 : 9);
        var d = new NetworkDiagnostics(new Adapters(Adapter()), NullLogger<NetworkDiagnostics>.Instance, pinger, dns, pingIntervalMs: 0);

        var r = await d.RunAsync(null, CancellationToken.None);

        Assert.Equal(3, r.Latency.Count);
        var gw = r.Latency.Single(l => l.Target.IsGateway);
        Assert.Equal(0, gw.LossPercent);
        Assert.Equal(NetworkDiagnostics.PingCount, gw.Sent);
        Assert.Equal(25, r.Latency.Single(l => l.Target.Address == "1.1.1.1").LossPercent);
        Assert.Contains(r.Dns, x => x.IsCurrent && x.Address == "192.168.1.1" && x.MedianMs == 30);
        Assert.Contains(r.Dns, x => x.Address == "9.9.9.9");
        Assert.Contains(r.Findings, f => f.Contains("beyond your router") || f.Contains("Some packets to one internet address"));
    }

    [Fact]
    public async Task Without_an_adapter_nothing_is_invented()
    {
        var d = new NetworkDiagnostics(new Adapters(null), NullLogger<NetworkDiagnostics>.Instance, new Pinger((_, _) => 5.0), new Dns(_ => 5), pingIntervalMs: 0);
        var r = await d.RunAsync(null, CancellationToken.None);
        Assert.DoesNotContain(r.Latency, l => l.Target.IsGateway);
        Assert.Contains(r.Findings, f => f.Contains("No router"));
    }

    [Fact]
    public void Planned_targets_name_every_address_that_will_be_contacted()
    {
        var d = new NetworkDiagnostics(new Adapters(Adapter()), NullLogger<NetworkDiagnostics>.Instance);
        var t = d.PlannedTargets();
        Assert.Equal(["192.168.1.1", "1.1.1.1", "8.8.8.8"], t.Select(x => x.Address).ToArray());
    }
}

public class NetworkTweakServiceTests
{
    private const string AdapterId = "{11111111-2222-3333-4444-555555555555}";
    private const string ClassPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
    private const string IfPath = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\" + AdapterId;

    /// <summary>A tiny pretend computer: DNS servers, TCP auto-tuning level and a registry, changed only by the scripts and calls the service makes.</summary>
    private sealed class World : IAdapterProvider, ISystemCommandRunner, IMachineRegistry, ISettingsStore
    {
        public record AdvEntry(string K, string V, string DN, string DV, string[] Valid, long? Max = null);
        public List<AdvEntry> Adv = [];
        public (long Rd, long Re)? Stats = (0, 0);
        public string AdapterType = "Ethernet";
        public bool CheckpointOk = true;
        public string? RestartedAdapter;
        public List<string> Dns = ["192.168.1.1"];
        public string TcpLevel = "Normal";
        public bool HasAdapter = true;
        public readonly List<(string Script, IReadOnlyDictionary<string, string>? Env)> Scripts = [];
        public readonly Dictionary<string, object> Reg = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> Store = new();

        public World() { Reg[ClassPath + @"\0007|NetCfgInstanceId"] = AdapterId; Reg[ClassPath + @"\0003|NetCfgInstanceId"] = "{other}"; }

        public IReadOnlyList<AdapterInfo> GetAdapters() => !HasAdapter ? [] :
            [new(AdapterId, "Ethernet", "Test NIC", AdapterType, true, false, null, [new AdapterAddress(IPAddress.Parse("192.168.1.20"), 24)], ["192.168.1.1"], Dns, 1_000_000_000, 7)];

        public Task<CommandResult> RunPowerShellAsync(string script, IReadOnlyDictionary<string, string>? environment, CancellationToken ct)
        {
            Scripts.Add((script, environment));
            if (script.Contains("Get-NetAdapterAdvancedProperty"))
            {
                var json = JsonSerializer.Serialize(new
                {
                    adv = Adv.Select(a => new { k = a.K, v = a.V, dn = a.DN, dv = a.DV, vdv = a.Valid, max = a.Max, min = (long?)null }),
                    stats = Stats is null ? null : new { rd = Stats.Value.Rd, re = Stats.Value.Re, od = 0L, oe = 0L },
                });
                return Task.FromResult(new CommandResult(0, json, ""));
            }
            if (script.Contains("Set-NetAdapterAdvancedProperty"))
            {
                Assert.Contains("-NoRestart", script);
                var i = environment!.ContainsKey("ONYX_KEY") ? Adv.FindIndex(a => a.K == environment["ONYX_KEY"]) : Adv.FindIndex(a => a.DN == environment["ONYX_DNAME"]);
                if (i < 0) return Task.FromResult(new CommandResult(1, "", "No such property"));
                var cur = Adv[i];
                Adv[i] = environment.ContainsKey("ONYX_KEY") ? cur with { V = environment["ONYX_VALUE"] } : cur with { DV = environment["ONYX_DVALUE"] };
                return Task.FromResult(new CommandResult(0, "", ""));
            }
            if (script.Contains("Checkpoint-Computer")) return Task.FromResult(CheckpointOk ? new CommandResult(0, "", "") : new CommandResult(1, "", "System Protection is turned off"));
            if (script.Contains("Restart-NetAdapter")) { RestartedAdapter = environment!["ONYX_ADAPTER"]; return Task.FromResult(new CommandResult(0, "", "")); }
            if (script.Contains("Set-DnsClientServerAddress"))
            {
                if (script.Contains("-ResetServerAddresses")) { Dns = ["192.168.1.1"]; Reg.Remove(IfPath + "|NameServer"); }
                else { Dns = environment!["ONYX_DNS"].Split(',').ToList(); Reg[IfPath + "|NameServer"] = environment["ONYX_DNS"]; }
                return Task.FromResult(new CommandResult(0, "", ""));
            }
            if (script.Contains("Set-NetTCPSetting")) { TcpLevel = environment!["ONYX_VALUE"]; return Task.FromResult(new CommandResult(0, "", "")); }
            if (script.Contains("Get-NetTCPSetting")) return Task.FromResult(new CommandResult(0, TcpLevel, ""));
            return Task.FromResult(new CommandResult(0, "", ""));
        }

        private static string K(string path, string name) => path + "|" + name;
        public int? GetDword(string path, string name) => Reg.TryGetValue(K(path, name), out var v) && v is int i ? i : null;
        public string? GetString(string path, string name) => Reg.TryGetValue(K(path, name), out var v) ? v as string : null;
        public void SetDword(string path, string name, int value) => Reg[K(path, name)] = value;
        public void DeleteValue(string path, string name) => Reg.Remove(K(path, name));
        public IReadOnlyList<string> GetSubKeyNames(string path) => Reg.Keys
            .Select(k => k.Split('|')[0]).Where(p => p.StartsWith(path + @"\", StringComparison.OrdinalIgnoreCase))
            .Select(p => p[(path.Length + 1)..].Split('\\')[0]).Distinct().ToList();

        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult(Store.TryGetValue(key, out var v) ? v : null);
        public Task SetAsync(string key, string value, CancellationToken ct = default) { Store[key] = value; return Task.CompletedTask; }
    }

    private static NetworkTweakService Make(World w, bool admin = true) =>
        new(w, w, w, w, () => admin, NullLogger<NetworkTweakService>.Instance);

    private static async Task<TweakInfo> Read(NetworkTweakService s, string id) => (await s.ReadAsync()).Single(t => t.Id == id);

    [Fact]
    public async Task Nothing_is_changed_without_administrator_rights()
    {
        var w = new World();
        var s = Make(w, admin: false);
        Assert.False(s.CanChangeSystem);
        var r = await s.ApplyAsync("dns", "cloudflare");
        Assert.False(r.Success);
        Assert.Contains("Administrator", r.Message);
        Assert.Equal(["192.168.1.1"], w.Dns);
        Assert.DoesNotContain(w.Scripts, x => x.Script.Contains("Set-"));
        Assert.False((await s.RevertAsync("dns")).Success);
    }

    [Fact]
    public async Task Dns_apply_passes_values_through_the_environment_and_restore_goes_back_to_automatic()
    {
        var w = new World();
        var s = Make(w);
        Assert.Equal(TweakStatus.Available, (await Read(s, "dns")).Status);

        var r = await s.ApplyAsync("dns", "cloudflare");
        Assert.True(r.Success, r.Message);
        Assert.Equal(["1.1.1.1", "1.0.0.1"], w.Dns);
        var apply = w.Scripts.Single(x => x.Script.Contains("Set-DnsClientServerAddress"));
        Assert.DoesNotContain("1.1.1.1", apply.Script);           // the value is never spliced into the script
        Assert.Equal("1.1.1.1,1.0.0.1", apply.Env!["ONYX_DNS"]);
        Assert.Equal("7", apply.Env["ONYX_IFINDEX"]);

        var now = await Read(s, "dns");
        Assert.Equal(TweakStatus.Applied, now.Status);
        Assert.True(now.CanRevert);
        Assert.Contains("automatic", now.Detail);

        var back = await s.RevertAsync("dns");
        Assert.True(back.Success, back.Message);
        Assert.Contains(w.Scripts, x => x.Script.Contains("-ResetServerAddresses"));
        Assert.Equal(["192.168.1.1"], w.Dns);
        Assert.Equal(TweakStatus.Available, (await Read(s, "dns")).Status);
    }

    [Fact]
    public async Task Dns_restore_brings_back_manually_set_servers_and_switching_providers_keeps_the_first_original()
    {
        var w = new World { Dns = ["10.0.0.53", "10.0.0.54"] };
        w.Reg[IfPath + "|NameServer"] = "10.0.0.53,10.0.0.54";
        var s = Make(w);

        Assert.True((await s.ApplyAsync("dns", "google")).Success);
        Assert.True((await s.ApplyAsync("dns", "quad9")).Success);
        Assert.Equal(["9.9.9.9", "149.112.112.112"], w.Dns);

        Assert.True((await s.RevertAsync("dns")).Success);
        Assert.Equal(["10.0.0.53", "10.0.0.54"], w.Dns);
    }

    [Fact]
    public async Task Dns_only_accepts_the_fixed_providers()
    {
        var w = new World();
        var s = Make(w);
        Assert.False((await s.ApplyAsync("dns", "6.6.6.6")).Success);
        Assert.False((await s.ApplyAsync("dns", "1.1.1.1; calc")).Success);
        Assert.False((await s.ApplyAsync("dns", null)).Success);
        Assert.DoesNotContain(w.Scripts, x => x.Script.Contains("Set-"));
        Assert.DoesNotContain(w.Store, kv => !string.IsNullOrEmpty(kv.Value));
    }

    [Fact]
    public async Task A_dns_server_already_in_use_is_reported_as_fine()
    {
        var s = Make(new World { Dns = ["8.8.8.8", "8.8.4.4"] });
        var t = await Read(s, "dns");
        Assert.Equal(TweakStatus.AlreadyOptimal, t.Status);
        Assert.Contains("Google", t.Detail);
    }

    [Fact]
    public async Task A_change_made_outside_onyxnet_discards_the_stale_backup_instead_of_restoring_it()
    {
        var w = new World();
        var s = Make(w);
        await s.ApplyAsync("dns", "cloudflare");
        w.Dns = ["192.168.1.1"]; // the user changed it back by hand
        var t = await Read(s, "dns");
        Assert.NotEqual(TweakStatus.Applied, t.Status);
        Assert.False((await s.RevertAsync("dns")).Success);
    }

    [Fact]
    public async Task Tcp_autotuning_is_restored_to_normal_and_the_original_level_comes_back()
    {
        var w = new World { TcpLevel = "Disabled" };
        var s = Make(w);
        Assert.Equal(TweakStatus.Available, (await Read(s, "tcpautotune")).Status);

        Assert.True((await s.ApplyAsync("tcpautotune", null)).Success);
        Assert.Equal("Normal", w.TcpLevel);
        Assert.Equal(TweakStatus.Applied, (await Read(s, "tcpautotune")).Status);

        Assert.True((await s.RevertAsync("tcpautotune")).Success);
        Assert.Equal("Disabled", w.TcpLevel);
    }

    [Fact]
    public async Task Tcp_autotuning_that_is_already_normal_is_left_alone()
    {
        var w = new World();
        var s = Make(w);
        Assert.Equal(TweakStatus.AlreadyOptimal, (await Read(s, "tcpautotune")).Status);
        var r = await s.ApplyAsync("tcpautotune", null);
        Assert.True(r.Success);
        Assert.DoesNotContain(w.Scripts, x => x.Script.Contains("Set-NetTCPSetting"));
    }

    [Fact]
    public async Task Adapter_power_saving_changes_only_the_power_bits_and_restores_the_original()
    {
        var w = new World();
        w.Reg[ClassPath + @"\0007|PnPCapabilities"] = 0x1;
        var s = Make(w);
        var before = await Read(s, "nicpower");
        Assert.Equal(TweakStatus.Available, before.Status);
        Assert.True(before.RequiresRestart);

        Assert.True((await s.ApplyAsync("nicpower", null)).Success);
        Assert.Equal(0x19, w.GetDword(ClassPath + @"\0007", "PnPCapabilities"));
        Assert.Equal(TweakStatus.Applied, (await Read(s, "nicpower")).Status);
        Assert.Null(w.GetDword(ClassPath + @"\0003", "PnPCapabilities")); // another adapter is never touched

        Assert.True((await s.RevertAsync("nicpower")).Success);
        Assert.Equal(0x1, w.GetDword(ClassPath + @"\0007", "PnPCapabilities"));
    }

    [Fact]
    public async Task Adapter_power_saving_removes_the_value_again_when_there_was_none()
    {
        var w = new World();
        var s = Make(w);
        await s.ApplyAsync("nicpower", null);
        Assert.Equal(0x18, w.GetDword(ClassPath + @"\0007", "PnPCapabilities"));
        await s.RevertAsync("nicpower");
        Assert.Null(w.GetDword(ClassPath + @"\0007", "PnPCapabilities"));
    }

    [Fact]
    public async Task Adapters_without_a_registry_entry_are_not_applicable()
    {
        var w = new World();
        w.Reg.Remove(ClassPath + @"\0007|NetCfgInstanceId");
        Assert.Equal(TweakStatus.NotApplicable, (await Read(Make(w), "nicpower")).Status);
        Assert.False((await Make(w).ApplyAsync("nicpower", null)).Success);
    }

    [Fact]
    public async Task Nagle_sets_both_values_and_restore_returns_each_to_its_original_state()
    {
        var w = new World();
        w.Reg[IfPath + "|TcpAckFrequency"] = 2; // present, TCPNoDelay absent
        var s = Make(w);
        Assert.Equal(TweakStatus.Available, (await Read(s, "nagle")).Status);

        Assert.True((await s.ApplyAsync("nagle", null)).Success);
        Assert.Equal(1, w.GetDword(IfPath, "TcpAckFrequency"));
        Assert.Equal(1, w.GetDword(IfPath, "TCPNoDelay"));
        Assert.Equal(TweakStatus.Applied, (await Read(s, "nagle")).Status);

        Assert.True((await s.RevertAsync("nagle")).Success);
        Assert.Equal(2, w.GetDword(IfPath, "TcpAckFrequency"));
        Assert.Null(w.GetDword(IfPath, "TCPNoDelay"));
    }

    [Fact]
    public async Task Restore_without_a_saved_original_refuses_to_guess()
    {
        var w = new World();
        var r = await Make(w).RevertAsync("nagle");
        Assert.False(r.Success);
        Assert.Contains("will not guess", r.Message);
    }

    [Fact]
    public async Task Without_an_active_adapter_the_adapter_tweaks_are_not_applicable_and_no_script_is_invented()
    {
        var w = new World { HasAdapter = false };
        var all = await Make(w).ReadAsync();
        Assert.Equal(TweakStatus.NotApplicable, all.Single(t => t.Id == "dns").Status);
        Assert.Equal(TweakStatus.NotApplicable, all.Single(t => t.Id == "nagle").Status);
        Assert.Null(Make(w).ActiveAdapterName);
    }

    [Fact]
    public async Task Every_tweak_states_what_it_cannot_do_and_the_exact_change()
    {
        var all = await Make(new World()).ReadAsync();
        Assert.Equal(NetworkTweakService.Order.Count, all.Count);
        foreach (var t in all)
        {
            Assert.False(string.IsNullOrWhiteSpace(t.Limits), t.Id);
            Assert.False(string.IsNullOrWhiteSpace(t.ExactChange), t.Id);
            Assert.False(string.IsNullOrWhiteSpace(t.Risk), t.Id);
        }
        Assert.Contains("does not reduce packet loss", all.Single(t => t.Id == "dns").Limits);
        Assert.DoesNotContain(all, t => t.Id.Contains("booster", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Flushing_the_dns_cache_has_nothing_to_restore()
    {
        var w = new World();
        var s = Make(w);
        Assert.True((await s.ApplyAsync("flushdns", null)).Success);
        Assert.Contains(w.Scripts, x => x.Script == "Clear-DnsClientCache");
        Assert.True((await s.RevertAsync("flushdns")).Success);
    }
}

public class ActiveAdapterTests
{
    private static AdapterInfo A(string name, string type, bool up, string? gw, long speed = 1000) =>
        new(name, name, name, type, up, false, null, [new AdapterAddress(IPAddress.Parse("192.168.1.2"), 24)], gw is null ? [] : [gw], [], speed, 1);

    [Fact]
    public void Picks_the_connected_physical_adapter_with_a_gateway()
    {
        var list = new[] { A("vpn", "Tunnel", true, "10.8.0.1", 9999), A("down", "Ethernet", false, "192.168.1.1"), A("nogw", "Ethernet", true, null), A("wifi", "Wireless80211", true, "192.168.1.1", 300) };
        Assert.Equal("wifi", ActiveAdapter.Pick(list)!.Name);
    }

    [Fact]
    public void Returns_null_when_nothing_is_connected()
    {
        Assert.Null(ActiveAdapter.Pick([A("a", "Ethernet", false, "192.168.1.1")]));
    }
}

public class NetworkTweakAdvancedTests
{
    private const string AdapterId = "{11111111-2222-3333-4444-555555555555}";

    private sealed class Computer : IAdapterProvider, ISystemCommandRunner, IMachineRegistry, ISettingsStore
    {
        public record Prop(string K, string V, string DN, string DV, string[] Valid, long? Max = null);
        public List<Prop> Adv = [];
        public (long Rd, long Re)? Stats = (0, 0);
        public string Type = "Ethernet";
        public string TcpLevel = "Normal";
        public List<string> Dns = ["192.168.1.1"];
        public bool CheckpointOk = true;
        public string? Restarted;
        public readonly List<(string Script, IReadOnlyDictionary<string, string>? Env)> Scripts = [];
        public readonly Dictionary<string, string> Store = new();
        public string Id = AdapterId;

        public IReadOnlyList<AdapterInfo> GetAdapters() =>
            [new(Id, "Ethernet", "Test NIC", Type, true, false, null, [new AdapterAddress(IPAddress.Parse("192.168.1.20"), 24)], ["192.168.1.1"], Dns, 1_000_000_000, 7)];

        public Task<CommandResult> RunPowerShellAsync(string script, IReadOnlyDictionary<string, string>? env, CancellationToken ct)
        {
            Scripts.Add((script, env));
            if (script.Contains("Get-NetAdapterAdvancedProperty"))
                return Task.FromResult(new CommandResult(0, JsonSerializer.Serialize(new
                {
                    adv = Adv.Select(a => new { k = a.K, v = a.V, dn = a.DN, dv = a.DV, vdv = a.Valid, max = a.Max, min = (long?)null }),
                    stats = Stats is null ? null : new { rd = Stats.Value.Rd, re = Stats.Value.Re, od = 0L, oe = 0L },
                }), ""));
            if (script.Contains("Set-NetAdapterAdvancedProperty"))
            {
                var i = env!.ContainsKey("ONYX_KEY") ? Adv.FindIndex(a => a.K == env["ONYX_KEY"]) : Adv.FindIndex(a => a.DN == env["ONYX_DNAME"]);
                if (i < 0) return Task.FromResult(new CommandResult(1, "", "No such property"));
                Adv[i] = env.ContainsKey("ONYX_KEY") ? Adv[i] with { V = env["ONYX_VALUE"], DV = env["ONYX_VALUE"] } : Adv[i] with { DV = env["ONYX_DVALUE"] };
                return Task.FromResult(new CommandResult(0, "", ""));
            }
            if (script.Contains("Checkpoint-Computer")) return Task.FromResult(CheckpointOk ? new CommandResult(0, "", "") : new CommandResult(1, "", "System Protection is turned off"));
            if (script.Contains("Restart-NetAdapter")) { Restarted = env!["ONYX_ADAPTER"]; return Task.FromResult(new CommandResult(0, "", "")); }
            if (script.Contains("Set-DnsClientServerAddress")) { Dns = script.Contains("-ResetServerAddresses") ? ["192.168.1.1"] : env!["ONYX_DNS"].Split(',').ToList(); return Task.FromResult(new CommandResult(0, "", "")); }
            if (script.Contains("Set-NetTCPSetting")) { TcpLevel = env!["ONYX_VALUE"]; return Task.FromResult(new CommandResult(0, "", "")); }
            if (script.Contains("Get-NetTCPSetting")) return Task.FromResult(new CommandResult(0, TcpLevel, ""));
            return Task.FromResult(new CommandResult(0, "", ""));
        }

        public int? GetDword(string path, string name) => null;
        public string? GetString(string path, string name) => null;
        public void SetDword(string path, string name, int value) { }
        public void DeleteValue(string path, string name) { }
        public IReadOnlyList<string> GetSubKeyNames(string path) => [];
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult(Store.TryGetValue(key, out var v) ? v : null);
        public Task SetAsync(string key, string value, CancellationToken ct = default) { Store[key] = value; return Task.CompletedTask; }
    }

    private static NetworkTweakService Make(Computer c, bool admin = true) => new(c, c, c, c, () => admin, NullLogger<NetworkTweakService>.Instance);
    private static async Task<TweakInfo> Read(NetworkTweakService s, string id) => (await s.ReadAsync()).Single(t => t.Id == id);

    private static Computer Wired() => new()
    {
        Adv =
        [
            new("*InterruptModeration", "1", "Interrupt Moderation", "Enabled", ["Disabled", "Enabled"]),
            new("*RSS", "0", "Receive Side Scaling", "Disabled", ["Disabled", "Enabled"]),
            new("*ReceiveBuffers", "256", "Receive Buffers", "256", [], 4096),
        ],
    };

    [Fact]
    public async Task Interrupt_moderation_is_changed_without_restarting_the_adapter_and_a_snapshot_comes_first()
    {
        var c = Wired();
        var s = Make(c);
        Assert.Equal(TweakStatus.Available, (await Read(s, "ifmod")).Status);

        var r = await s.ApplyAsync("ifmod", null);
        Assert.True(r.Success, r.Message);
        Assert.Equal("0", c.Adv.Single(a => a.K == "*InterruptModeration").V);
        var set = c.Scripts.Single(x => x.Script.Contains("Set-NetAdapterAdvancedProperty"));
        Assert.Equal("*InterruptModeration", set.Env!["ONYX_KEY"]);
        Assert.DoesNotContain("*InterruptModeration", set.Script); // values travel in the environment

        var snaps = await s.ListSnapshotsAsync();
        Assert.Single(snaps);
        Assert.StartsWith("Before:", snaps[0].Label);
        Assert.Equal("1", snaps[0].Tweaks["ifmod"]["value"]);   // the snapshot holds the value from before the change
        Assert.Equal(TweakStatus.Applied, (await Read(s, "ifmod")).Status);

        Assert.True((await s.RevertAsync("ifmod")).Success);
        Assert.Equal("1", c.Adv.Single(a => a.K == "*InterruptModeration").V);
    }

    [Fact]
    public async Task Rss_that_is_off_is_turned_on_and_a_missing_driver_setting_is_not_applicable()
    {
        var c = Wired();
        var s = Make(c);
        Assert.Equal(TweakStatus.Available, (await Read(s, "rss")).Status);
        Assert.Equal(TweakStatus.NotApplicable, (await Read(s, "eee")).Status);
        Assert.False((await s.ApplyAsync("eee", null)).Success);
        Assert.True((await s.ApplyAsync("rss", null)).Success);
        Assert.Equal("1", c.Adv.Single(a => a.K == "*RSS").V);
    }

    [Fact]
    public async Task Receive_buffers_are_offered_only_when_the_adapter_really_dropped_packets()
    {
        var quiet = Wired();
        var s0 = Make(quiet);
        var t0 = await Read(s0, "rxbuf");
        Assert.Equal(TweakStatus.AlreadyOptimal, t0.Status);
        Assert.Contains("would not help", t0.Detail);
        Assert.False((await s0.ApplyAsync("rxbuf", null)).Success);
        Assert.Equal("256", quiet.Adv.Single(a => a.K == "*ReceiveBuffers").V);

        var dropping = Wired();
        dropping.Stats = (1500, 0);
        var s1 = Make(dropping);
        var t1 = await Read(s1, "rxbuf");
        Assert.Equal(TweakStatus.Available, t1.Status);
        Assert.Contains("1,500", t1.Detail);
        Assert.True((await s1.ApplyAsync("rxbuf", null)).Success);
        Assert.Equal("512", dropping.Adv.Single(a => a.K == "*ReceiveBuffers").V); // doubled, never more than the driver's maximum
        Assert.True((await s1.RevertAsync("rxbuf")).Success);
        Assert.Equal("256", dropping.Adv.Single(a => a.K == "*ReceiveBuffers").V);
    }

    [Fact]
    public async Task Wifi_settings_only_appear_on_wifi_and_only_accept_values_the_driver_lists()
    {
        var wired = Wired();
        Assert.Equal(TweakStatus.NotApplicable, (await Read(Make(wired), "wifiband")).Status);

        var wifi = Wired();
        wifi.Type = "Wireless80211";
        wifi.Adv.Add(new("", "Prefer 5 GHz band", "Preferred Band", "No Preference", ["No Preference", "Prefer 2.4GHz Band", "Prefer 5GHz Band"]));
        var s = Make(wifi);
        var info = await Read(s, "wifiband");
        Assert.Equal(TweakStatus.Available, info.Status);
        Assert.Equal(3, info.Options.Count);

        Assert.False((await s.ApplyAsync("wifiband", "Prefer 6GHz; calc")).Success);
        Assert.Empty(await s.ListSnapshotsAsync()); // a refused request leaves nothing behind
        Assert.True((await s.ApplyAsync("wifiband", "Prefer 5GHz Band")).Success);
        Assert.Equal("Prefer 5GHz Band", wifi.Adv.Single(a => a.DN == "Preferred Band").DV);
        Assert.True((await s.RevertAsync("wifiband")).Success);
        Assert.Equal("No Preference", wifi.Adv.Single(a => a.DN == "Preferred Band").DV);
    }

    [Fact]
    public async Task Restoring_a_snapshot_puts_every_changed_setting_back_and_saves_the_state_before_restoring()
    {
        var c = Wired();
        c.TcpLevel = "Restricted";
        var s = Make(c);
        var before = await s.CreateSnapshotAsync("Start");
        Assert.True((await s.ApplyAsync("dns", "cloudflare")).Success);
        Assert.True((await s.ApplyAsync("ifmod", null)).Success);
        Assert.True((await s.ApplyAsync("tcpautotune", null)).Success);
        Assert.Equal("Normal", c.TcpLevel);

        var r = await s.RestoreSnapshotAsync(before);
        Assert.True(r.Success, r.Message);
        Assert.Equal(["192.168.1.1"], c.Dns);
        Assert.Equal("1", c.Adv.Single(a => a.K == "*InterruptModeration").V);
        Assert.Equal("Restricted", c.TcpLevel);
        Assert.Contains((await s.ListSnapshotsAsync()), x => x.Label.StartsWith("Before restoring"));
        Assert.Equal(TweakStatus.Available, (await Read(s, "ifmod")).Status); // leftover backups were cleared
    }

    [Fact]
    public async Task A_snapshot_from_another_adapter_or_without_admin_rights_is_refused()
    {
        var c = Wired();
        var s = Make(c);
        var snap = await s.CreateSnapshotAsync("x");
        Assert.False((await Make(c, admin: false).RestoreSnapshotAsync(snap)).Success);
        var foreign = snap with { AdapterId = "{OTHER}", AdapterName = "Other NIC" };
        var r = await s.RestoreSnapshotAsync(foreign);
        Assert.False(r.Success);
        Assert.Contains("different adapter", r.Message);
    }

    [Fact]
    public async Task A_tampered_snapshot_cannot_write_anything_that_is_not_an_onyxnet_setting()
    {
        var c = Wired();
        var s = Make(c);
        var evil = new SettingsSnapshot("x", DateTimeOffset.UtcNow, "evil", AdapterId, "Ethernet", new Dictionary<string, IReadOnlyDictionary<string, string?>>
        {
            ["ifmod"] = new Dictionary<string, string?> { ["keyword"] = "*SomethingElse", ["value"] = "0" },
            ["rss"] = new Dictionary<string, string?> { ["keyword"] = "*RSS", ["value"] = "1; Remove-Item C:\\" },
            ["dns"] = new Dictionary<string, string?> { ["static"] = "1", ["servers"] = "not-an-ip,1.1.1.1" },
            ["tcpautotune"] = new Dictionary<string, string?> { ["level"] = "Disabled; calc" },
            ["registry-run"] = new Dictionary<string, string?> { ["value"] = "1" },
        });
        var scriptsBefore = c.Scripts.Count;
        var r = await s.RestoreSnapshotAsync(evil);
        Assert.False(r.Success);
        Assert.DoesNotContain(c.Scripts.Skip(scriptsBefore), x => x.Script.Contains("Set-NetAdapterAdvancedProperty") || x.Script.Contains("Set-DnsClientServerAddress") || x.Script.Contains("Set-NetTCPSetting"));
        Assert.Equal("0", c.Adv.Single(a => a.K == "*RSS").V);
    }

    [Fact]
    public async Task Restore_point_and_adapter_restart_need_admin_and_report_windows_own_reason()
    {
        var c = Wired();
        Assert.False((await Make(c, admin: false).CreateRestorePointAsync()).Success);
        Assert.False((await Make(c, admin: false).RestartAdapterAsync()).Success);

        var s = Make(c);
        Assert.True((await s.CreateRestorePointAsync()).Success);
        c.CheckpointOk = false;
        var fail = await s.CreateRestorePointAsync();
        Assert.False(fail.Success);
        Assert.Contains("System Protection is turned off", fail.Message);

        Assert.True((await s.RestartAdapterAsync()).Success);
        Assert.Equal("Ethernet", c.Restarted);
    }
}

public class SnapshotFileTests
{
    private static SettingsSnapshot Sample() => new("abc", new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero), "Before: DNS server", "{GUID}", "Ethernet",
        new Dictionary<string, IReadOnlyDictionary<string, string?>> { ["dns"] = new Dictionary<string, string?> { ["static"] = "0", ["servers"] = "192.168.1.1" }, ["nagle"] = new Dictionary<string, string?> { ["TCPNoDelay"] = null } });

    [Fact]
    public void A_snapshot_survives_export_and_import_including_unset_values()
    {
        var back = SnapshotFile.TryParse(SnapshotFile.Serialize(Sample()), out var error);
        Assert.Equal("", error);
        Assert.NotNull(back);
        Assert.Equal("{GUID}", back!.AdapterId);
        Assert.Equal("192.168.1.1", back.Tweaks["dns"]["servers"]);
        Assert.Null(back.Tweaks["nagle"]["TCPNoDelay"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"format\":\"something-else\",\"version\":1}")]
    [InlineData("{\"format\":\"onyxnet-network-snapshot\",\"version\":99,\"adapterId\":\"x\",\"tweaks\":{\"dns\":{}}}")]
    [InlineData("{\"format\":\"onyxnet-network-snapshot\",\"version\":1,\"adapterId\":\"x\",\"tweaks\":{}}")]
    public void Files_that_are_not_valid_snapshots_are_refused_with_a_reason(string json)
    {
        Assert.Null(SnapshotFile.TryParse(json, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void Oversized_files_and_oversized_values_are_refused()
    {
        Assert.Null(SnapshotFile.TryParse(new string(' ', SnapshotFile.MaxBytes + 1), out _));
        var big = Sample() with { Tweaks = new Dictionary<string, IReadOnlyDictionary<string, string?>> { ["dns"] = new Dictionary<string, string?> { ["servers"] = new string('9', 5000) } } };
        Assert.Null(SnapshotFile.TryParse(SnapshotFile.Serialize(big), out var error));
        Assert.Contains("too long", error);
    }
}

public class NetworkLoadTestTests
{
    private sealed class State { public volatile bool Loaded; }

    private sealed class Pinger(State st, double idle, double loaded, bool answerIdle = true) : IPinger, IMtuPinger
    {
        public Task<double?> PingAsync(IPAddress address, int timeoutMs, CancellationToken ct) =>
            Task.FromResult<double?>(st.Loaded ? loaded : answerIdle ? idle : null);

        public int MtuLimit = 1472;
        public Task<DontFragmentResult> PingAsync(IPAddress address, int payloadBytes, int timeoutMs, CancellationToken ct) =>
            Task.FromResult(MtuLimit < 0 ? DontFragmentResult.NoReply : payloadBytes <= MtuLimit ? DontFragmentResult.Reply : DontFragmentResult.TooBig);
    }

    private sealed class Load(State st, bool fail = false) : ILoadGenerator
    {
        private async Task<long> Run(TimeSpan d, CancellationToken ct)
        {
            if (fail) throw new IOException("host unreachable");
            st.Loaded = true;
            try { await Task.Delay(d, ct); } finally { st.Loaded = false; }
            return 12_500_000;
        }
        public Task<long> RunDownloadAsync(TimeSpan duration, CancellationToken ct) => Run(duration, ct);
        public Task<long> RunUploadAsync(TimeSpan duration, CancellationToken ct) => Run(duration, ct);
    }

    private static NetworkLoadTest Make(Pinger p, ILoadGenerator l) => new(NullLogger<NetworkLoadTest>.Instance, p, p, l,
        TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(160), pingIntervalMs: 5);

    [Fact]
    public async Task A_big_rise_in_delay_under_load_is_graded_poor_and_the_fix_is_placed_on_the_router()
    {
        var st = new State();
        var r = await Make(new Pinger(st, 10, 180), new Load(st)).RunBufferbloatAsync(null, CancellationToken.None);
        Assert.Equal("D", r.Grade);
        Assert.True(r.Download.ThroughputMbps > 0);
        Assert.Contains(r.Findings, f => f.Contains("Smart Queue Management") && f.Contains("cannot fix"));
    }

    [Fact]
    public async Task Stable_delay_under_load_is_graded_a_and_does_not_claim_a_problem()
    {
        var st = new State();
        var r = await Make(new Pinger(st, 10, 12), new Load(st)).RunBufferbloatAsync(null, CancellationToken.None);
        Assert.Equal("A", r.Grade);
        Assert.DoesNotContain(r.Findings, f => f.Contains("Smart Queue"));
    }

    [Fact]
    public async Task Without_ping_replies_or_without_load_the_result_is_unknown_not_invented()
    {
        var st = new State();
        var silent = await Make(new Pinger(st, 10, 12, answerIdle: false), new Load(st)).RunBufferbloatAsync(null, CancellationToken.None);
        Assert.Equal("Unknown", silent.Grade);
        Assert.Contains(silent.Findings, f => f.Contains("block ping"));

        var st2 = new State();
        var noLoad = await Make(new Pinger(st2, 10, 12), new Load(st2, fail: true)).RunBufferbloatAsync(null, CancellationToken.None);
        Assert.Equal("Unknown", noLoad.Grade);
        Assert.Contains(noLoad.Findings, f => f.Contains("could not be generated"));
    }

    [Fact]
    public async Task Cancelling_stops_the_test()
    {
        var st = new State();
        using var cts = new CancellationTokenSource(30);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Make(new Pinger(st, 10, 12), new Load(st)).RunBufferbloatAsync(null, cts.Token));
    }

    [Fact]
    public async Task Path_mtu_is_found_by_halving_and_a_normal_1500_needs_no_search()
    {
        var st = new State();
        var p = new Pinger(st, 10, 10) { MtuLimit = 1464 };
        var r = await Make(p, new Load(st)).RunMtuAsync(CancellationToken.None);
        Assert.Equal(1492, r.PathMtu);
        Assert.Contains(r.Notes, n => n.Contains("PPPoE"));

        var full = await Make(new Pinger(st, 10, 10), new Load(st)).RunMtuAsync(CancellationToken.None);
        Assert.Equal(1500, full.PathMtu);

        var none = await Make(new Pinger(st, 10, 10) { MtuLimit = -1 }, new Load(st)).RunMtuAsync(CancellationToken.None);
        Assert.Null(none.PathMtu);
        Assert.False(string.IsNullOrEmpty(none.Error));
    }
}
