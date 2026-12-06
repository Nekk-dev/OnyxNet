using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Network.Optimizer;

/// <summary>
/// The few Windows network settings that are documented, reversible and can make a real difference. Each one reads its current state,
/// stores the original value before changing anything, and can be put back. Nothing is changed without administrator rights.
/// Variable values reach PowerShell through environment variables, never as script text.
/// </summary>
public sealed class NetworkTweakService : INetworkTweaks
{
    public const string DnsId = "dns";
    public const string NicPowerId = "nicpower";
    public const string TcpAutoTuneId = "tcpautotune";
    public const string NagleId = "nagle";
    public const string FlushDnsId = "flushdns";

    private const string ClassPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
    private const string InterfacesPath = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces";
    /// <summary>PnPCapabilities bit 0x08 = "Allow the computer to turn off this device"; 0x10 = wake-related. 0x18 is the documented "off" value.</summary>
    public const int PowerOffMask = 0x18;

    public static readonly IReadOnlyDictionary<string, (string Label, string[] Servers)> DnsProviders = new Dictionary<string, (string, string[])>
    {
        ["cloudflare"] = ("Cloudflare (1.1.1.1, 1.0.0.1)", ["1.1.1.1", "1.0.0.1"]),
        ["google"] = ("Google (8.8.8.8, 8.8.4.4)", ["8.8.8.8", "8.8.4.4"]),
        ["quad9"] = ("Quad9 (9.9.9.9, 149.112.112.112)", ["9.9.9.9", "149.112.112.112"]),
    };

    private static readonly string[] TcpLevels = ["Disabled", "HighlyRestricted", "Restricted", "Normal", "Experimental"];

    private readonly IAdapterProvider _adapters;
    private readonly ISystemCommandRunner _runner;
    private readonly IMachineRegistry _registry;
    private readonly ISettingsStore _settings;
    private readonly Func<bool> _isAdministrator;
    private readonly ILogger<NetworkTweakService> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public NetworkTweakService(IAdapterProvider adapters, ISystemCommandRunner runner, IMachineRegistry registry,
        ISettingsStore settings, Func<bool> isAdministrator, ILogger<NetworkTweakService> log)
    {
        _adapters = adapters;
        _runner = runner;
        _registry = registry;
        _settings = settings;
        _isAdministrator = isAdministrator;
        _log = log;
    }

    public bool CanChangeSystem => _isAdministrator();

    public string? ActiveAdapterName => ActiveAdapter.Pick(_adapters.GetAdapters())?.Name;

    // ---- reading ----

    public async Task<IReadOnlyList<TweakInfo>> ReadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var a = ActiveAdapter.Pick(_adapters.GetAdapters());
            return
            [
                await ReadDnsAsync(a).ConfigureAwait(false),
                await ReadNicPowerAsync(a).ConfigureAwait(false),
                await ReadTcpAsync(ct).ConfigureAwait(false),
                await ReadNagleAsync(a).ConfigureAwait(false),
                ReadFlush(),
            ];
        }
        finally { _gate.Release(); }
    }

    private async Task<TweakInfo> ReadDnsAsync(AdapterInfo? a)
    {
        if (a is null) return Info(DnsId, TweakStatus.NotApplicable, "No active adapter", "No adapter with an internet connection was found.");
        var servers = Ipv4(a.DnsServers);
        var isStatic = !string.IsNullOrWhiteSpace(_registry.GetString($@"{InterfacesPath}\{a.Id}", "NameServer"));
        var current = servers.Count == 0
            ? "No IPv4 DNS server"
            : $"{(isStatic ? "Set manually" : "Automatic (from your router)")}: {string.Join(", ", servers)}";

        var backup = await LoadBackupAsync(DnsId).ConfigureAwait(false);
        if (backup is not null)
        {
            if (SameSet(Split(backup.Applied), servers))
                return Info(DnsId, TweakStatus.Applied, current, $"Original: {DescribeOriginalDns(backup)}", options: DnsOptions());
            await ClearBackupAsync(DnsId).ConfigureAwait(false); // changed outside ONYXNET since, so the old backup would be wrong to restore
        }

        var known = DnsProviders.FirstOrDefault(p => SameSet(p.Value.Servers, servers));
        if (known.Key is not null)
            return Info(DnsId, TweakStatus.AlreadyOptimal, current, $"Already using {known.Value.Label}.", options: DnsOptions());
        return Info(DnsId, TweakStatus.Available, current, null, options: DnsOptions());
    }

    private async Task<TweakInfo> ReadNicPowerAsync(AdapterInfo? a)
    {
        if (a is null) return Info(NicPowerId, TweakStatus.NotApplicable, "No active adapter", "No adapter with an internet connection was found.");
        var key = FindClassKey(a);
        if (key is null)
            return Info(NicPowerId, TweakStatus.NotApplicable, "Not available", "This adapter has no power-management setting in the registry (common for virtual adapters).");
        var v = _registry.GetDword(key, "PnPCapabilities");
        var off = v is { } x && (x & PowerOffMask) == PowerOffMask;
        var current = off ? "Windows may NOT switch this adapter off" : "Windows may switch this adapter off to save power";

        var backup = await LoadBackupAsync(NicPowerId).ConfigureAwait(false);
        if (backup is not null)
        {
            if (off) return Info(NicPowerId, TweakStatus.Applied, current, $"Adapter: {a.Name}", restart: true);
            await ClearBackupAsync(NicPowerId).ConfigureAwait(false);
        }
        return off
            ? Info(NicPowerId, TweakStatus.AlreadyOptimal, current, $"Adapter: {a.Name}")
            : Info(NicPowerId, TweakStatus.Available, current, $"Adapter: {a.Name}", restart: true);
    }

    private async Task<TweakInfo> ReadTcpAsync(CancellationToken ct)
    {
        var r = await _runner.RunPowerShellAsync("(Get-NetTCPSetting -SettingName Internet).AutoTuningLevelLocal", null, ct).ConfigureAwait(false);
        var level = r.Output.Trim();
        if (!r.Ok || !TcpLevels.Contains(level, StringComparer.OrdinalIgnoreCase))
            return Info(TcpAutoTuneId, TweakStatus.Unknown, "Could not be read", string.IsNullOrWhiteSpace(r.Error) ? "Get-NetTCPSetting returned no usable value." : r.Error);

        var backup = await LoadBackupAsync(TcpAutoTuneId).ConfigureAwait(false);
        if (backup is not null)
        {
            if (level.Equals(backup.Applied, StringComparison.OrdinalIgnoreCase))
                return Info(TcpAutoTuneId, TweakStatus.Applied, $"Receive window auto-tuning: {level}", $"Original: {backup.Original.GetValueOrDefault("level")}");
            await ClearBackupAsync(TcpAutoTuneId).ConfigureAwait(false);
        }
        return level.Equals("Normal", StringComparison.OrdinalIgnoreCase)
            ? Info(TcpAutoTuneId, TweakStatus.AlreadyOptimal, "Receive window auto-tuning: Normal", "This is the Windows default. Nothing to change.")
            : Info(TcpAutoTuneId, TweakStatus.Available, $"Receive window auto-tuning: {level}", "Something turned this down from the default (Normal).");
    }

    private async Task<TweakInfo> ReadNagleAsync(AdapterInfo? a)
    {
        if (a is null) return Info(NagleId, TweakStatus.NotApplicable, "No active adapter", "No adapter with an internet connection was found.");
        var path = $@"{InterfacesPath}\{a.Id}";
        var ack = _registry.GetDword(path, "TcpAckFrequency");
        var nd = _registry.GetDword(path, "TCPNoDelay");
        var off = ack == 1 && nd == 1;
        var current = off ? "Nagle and delayed ACKs are off for this adapter" : "Windows defaults (Nagle on, ACKs delayed)";

        var backup = await LoadBackupAsync(NagleId).ConfigureAwait(false);
        if (backup is not null)
        {
            if (off) return Info(NagleId, TweakStatus.Applied, current, $"Adapter: {a.Name}");
            await ClearBackupAsync(NagleId).ConfigureAwait(false);
        }
        return off
            ? Info(NagleId, TweakStatus.AlreadyOptimal, current, $"Adapter: {a.Name}")
            : Info(NagleId, TweakStatus.Available, current, $"Adapter: {a.Name}");
    }

    private static TweakInfo ReadFlush() => Info(FlushDnsId, TweakStatus.Available, "Action, not a setting", null);

    // ---- applying ----

    public async Task<TweakResult> ApplyAsync(string id, string? option, CancellationToken ct = default)
    {
        if (!_isAdministrator()) return new TweakResult(false, "Administrator rights are needed to change network settings. Restart ONYXNET as administrator first.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var a = ActiveAdapter.Pick(_adapters.GetAdapters());
            var result = id switch
            {
                DnsId => await ApplyDnsAsync(a, option, ct).ConfigureAwait(false),
                NicPowerId => await ApplyNicPowerAsync(a).ConfigureAwait(false),
                TcpAutoTuneId => await ApplyTcpAsync(ct).ConfigureAwait(false),
                NagleId => await ApplyNagleAsync(a).ConfigureAwait(false),
                FlushDnsId => await ApplyFlushAsync(ct).ConfigureAwait(false),
                _ => new TweakResult(false, "Unknown tweak."),
            };
            _log.LogInformation("Network tweak {Id} apply: {Success} {Message}", id, result.Success, result.Message);
            return result;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or PlatformNotSupportedException)
        {
            _log.LogWarning(ex, "Network tweak {Id} failed", id);
            return new TweakResult(false, $"Windows refused the change: {ex.Message}");
        }
        finally { _gate.Release(); }
    }

    private async Task<TweakResult> ApplyDnsAsync(AdapterInfo? a, string? option, CancellationToken ct)
    {
        if (a is null) return new TweakResult(false, "No active adapter was found.");
        if (option is null || !DnsProviders.TryGetValue(option, out var provider)) return new TweakResult(false, "Choose one of the listed DNS providers.");

        var original = Ipv4(a.DnsServers);
        var isStatic = !string.IsNullOrWhiteSpace(_registry.GetString($@"{InterfacesPath}\{a.Id}", "NameServer"));
        var existing = await LoadBackupAsync(DnsId).ConfigureAwait(false);
        // Keep the very first original when the user switches from one provider to another.
        var backup = existing is not null && SameSet(Split(existing.Applied), original)
            ? existing with { Applied = string.Join(",", provider.Servers) }
            : new TweakBackup(new Dictionary<string, string?> { ["static"] = isStatic ? "1" : "0", ["servers"] = string.Join(",", original) }, string.Join(",", provider.Servers));
        await SaveBackupAsync(DnsId, backup).ConfigureAwait(false);

        var env = new Dictionary<string, string>
        {
            ["ONYX_IFINDEX"] = a.InterfaceIndex.ToString(CultureInfo.InvariantCulture),
            ["ONYX_DNS"] = string.Join(",", provider.Servers),
        };
        var r = await _runner.RunPowerShellAsync(
            "Set-DnsClientServerAddress -InterfaceIndex ([int]$env:ONYX_IFINDEX) -ServerAddresses ($env:ONYX_DNS -split ','); Clear-DnsClientCache", env, ct).ConfigureAwait(false);
        if (!r.Ok)
        {
            if (existing is null) await ClearBackupAsync(DnsId).ConfigureAwait(false);
            return new TweakResult(false, $"DNS was not changed: {FirstLine(r.Error, r.Output)}");
        }
        return new TweakResult(true, $"DNS on {a.Name} is now {provider.Label}. The name cache was cleared.");
    }

    private async Task<TweakResult> ApplyNicPowerAsync(AdapterInfo? a)
    {
        if (a is null) return new TweakResult(false, "No active adapter was found.");
        var key = FindClassKey(a);
        if (key is null) return new TweakResult(false, "This adapter has no power-management setting.");

        var cur = _registry.GetDword(key, "PnPCapabilities");
        await SaveBackupAsync(NicPowerId, new TweakBackup(new Dictionary<string, string?> { ["value"] = cur?.ToString(CultureInfo.InvariantCulture) }, "")).ConfigureAwait(false);
        _registry.SetDword(key, "PnPCapabilities", (cur ?? 0) | PowerOffMask);
        return new TweakResult(true, $"Windows may no longer switch {a.Name} off. It takes effect after the adapter is disabled and enabled again, or after a restart.");
    }

    private async Task<TweakResult> ApplyTcpAsync(CancellationToken ct)
    {
        var read = await _runner.RunPowerShellAsync("(Get-NetTCPSetting -SettingName Internet).AutoTuningLevelLocal", null, ct).ConfigureAwait(false);
        var level = read.Output.Trim();
        if (!read.Ok || !TcpLevels.Contains(level, StringComparer.OrdinalIgnoreCase)) return new TweakResult(false, "The current value could not be read, so nothing was changed.");
        if (level.Equals("Normal", StringComparison.OrdinalIgnoreCase)) return new TweakResult(true, "Already Normal (the Windows default). Nothing changed.");

        await SaveBackupAsync(TcpAutoTuneId, new TweakBackup(new Dictionary<string, string?> { ["level"] = level }, "Normal")).ConfigureAwait(false);
        var r = await _runner.RunPowerShellAsync("Set-NetTCPSetting -SettingName Internet -AutoTuningLevelLocal $env:ONYX_VALUE",
            new Dictionary<string, string> { ["ONYX_VALUE"] = "Normal" }, ct).ConfigureAwait(false);
        if (!r.Ok)
        {
            await ClearBackupAsync(TcpAutoTuneId).ConfigureAwait(false);
            return new TweakResult(false, $"Auto-tuning was not changed: {FirstLine(r.Error, r.Output)}");
        }
        return new TweakResult(true, $"TCP receive window auto-tuning was {level} and is now Normal. It applies to new connections.");
    }

    private async Task<TweakResult> ApplyNagleAsync(AdapterInfo? a)
    {
        if (a is null) return new TweakResult(false, "No active adapter was found.");
        var path = $@"{InterfacesPath}\{a.Id}";
        var original = new Dictionary<string, string?>
        {
            ["TcpAckFrequency"] = _registry.GetDword(path, "TcpAckFrequency")?.ToString(CultureInfo.InvariantCulture),
            ["TCPNoDelay"] = _registry.GetDword(path, "TCPNoDelay")?.ToString(CultureInfo.InvariantCulture),
        };
        await SaveBackupAsync(NagleId, new TweakBackup(original, "")).ConfigureAwait(false);
        _registry.SetDword(path, "TcpAckFrequency", 1);
        _registry.SetDword(path, "TCPNoDelay", 1);
        return new TweakResult(true, $"Nagle and delayed ACKs are off for {a.Name}. New TCP connections use it; running programs may need a restart.");
    }

    private async Task<TweakResult> ApplyFlushAsync(CancellationToken ct)
    {
        var r = await _runner.RunPowerShellAsync("Clear-DnsClientCache", null, ct).ConfigureAwait(false);
        return r.Ok ? new TweakResult(true, "The DNS cache was cleared.") : new TweakResult(false, $"The DNS cache was not cleared: {FirstLine(r.Error, r.Output)}");
    }

    // ---- restoring ----

    public async Task<TweakResult> RevertAsync(string id, CancellationToken ct = default)
    {
        if (!_isAdministrator()) return new TweakResult(false, "Administrator rights are needed to restore network settings. Restart ONYXNET as administrator first.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (id == FlushDnsId) return new TweakResult(true, "Nothing to restore: the DNS cache simply refills.");
            var backup = await LoadBackupAsync(id).ConfigureAwait(false);
            if (backup is null) return new TweakResult(false, "ONYXNET holds no saved original for this setting, so it will not guess one.");

            var a = ActiveAdapter.Pick(_adapters.GetAdapters());
            var result = id switch
            {
                DnsId => await RevertDnsAsync(a, backup, ct).ConfigureAwait(false),
                NicPowerId => RevertNicPower(a, backup),
                TcpAutoTuneId => await RevertTcpAsync(backup, ct).ConfigureAwait(false),
                NagleId => RevertNagle(a, backup),
                _ => new TweakResult(false, "Unknown tweak."),
            };
            if (result.Success) await ClearBackupAsync(id).ConfigureAwait(false);
            _log.LogInformation("Network tweak {Id} restore: {Success} {Message}", id, result.Success, result.Message);
            return result;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or PlatformNotSupportedException)
        {
            return new TweakResult(false, $"Windows refused the change: {ex.Message}");
        }
        finally { _gate.Release(); }
    }

    private async Task<TweakResult> RevertDnsAsync(AdapterInfo? a, TweakBackup b, CancellationToken ct)
    {
        if (a is null) return new TweakResult(false, "No active adapter was found. Connect to the network the change was made on, then restore.");
        var wasStatic = b.Original.GetValueOrDefault("static") == "1";
        var servers = Split(b.Original.GetValueOrDefault("servers") ?? "");
        if (wasStatic && (servers.Count == 0 || servers.Any(s => !IPAddress.TryParse(s, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)))
            return new TweakResult(false, "The saved DNS servers are not valid, so nothing was changed.");

        var env = new Dictionary<string, string> { ["ONYX_IFINDEX"] = a.InterfaceIndex.ToString(CultureInfo.InvariantCulture), ["ONYX_DNS"] = string.Join(",", servers) };
        var script = wasStatic
            ? "Set-DnsClientServerAddress -InterfaceIndex ([int]$env:ONYX_IFINDEX) -ServerAddresses ($env:ONYX_DNS -split ','); Clear-DnsClientCache"
            : "Set-DnsClientServerAddress -InterfaceIndex ([int]$env:ONYX_IFINDEX) -ResetServerAddresses; Clear-DnsClientCache";
        var r = await _runner.RunPowerShellAsync(script, env, ct).ConfigureAwait(false);
        return r.Ok
            ? new TweakResult(true, wasStatic ? $"DNS on {a.Name} is back to {string.Join(", ", servers)}." : $"DNS on {a.Name} is automatic again (from your router).")
            : new TweakResult(false, $"DNS was not restored: {FirstLine(r.Error, r.Output)}");
    }

    private TweakResult RevertNicPower(AdapterInfo? a, TweakBackup b)
    {
        if (a is null) return new TweakResult(false, "No active adapter was found.");
        var key = FindClassKey(a);
        if (key is null) return new TweakResult(false, "The adapter's registry key was not found.");
        var v = b.Original.GetValueOrDefault("value");
        if (v is null) _registry.DeleteValue(key, "PnPCapabilities");
        else if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) _registry.SetDword(key, "PnPCapabilities", i);
        else return new TweakResult(false, "The saved value is not valid, so nothing was changed.");
        return new TweakResult(true, "Power management is back to what it was. It takes effect after the adapter is disabled and enabled again, or after a restart.");
    }

    private async Task<TweakResult> RevertTcpAsync(TweakBackup b, CancellationToken ct)
    {
        var level = b.Original.GetValueOrDefault("level");
        var match = TcpLevels.FirstOrDefault(l => l.Equals(level, StringComparison.OrdinalIgnoreCase));
        if (match is null) return new TweakResult(false, "The saved value is not valid, so nothing was changed.");
        var r = await _runner.RunPowerShellAsync("Set-NetTCPSetting -SettingName Internet -AutoTuningLevelLocal $env:ONYX_VALUE",
            new Dictionary<string, string> { ["ONYX_VALUE"] = match }, ct).ConfigureAwait(false);
        return r.Ok ? new TweakResult(true, $"Auto-tuning is back to {match}.") : new TweakResult(false, $"Auto-tuning was not restored: {FirstLine(r.Error, r.Output)}");
    }

    private TweakResult RevertNagle(AdapterInfo? a, TweakBackup b)
    {
        if (a is null) return new TweakResult(false, "No active adapter was found.");
        var path = $@"{InterfacesPath}\{a.Id}";
        foreach (var name in new[] { "TcpAckFrequency", "TCPNoDelay" })
        {
            var v = b.Original.GetValueOrDefault(name);
            if (v is null) _registry.DeleteValue(path, name);
            else if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) _registry.SetDword(path, name, i);
            else return new TweakResult(false, "The saved value is not valid, so nothing was changed.");
        }
        return new TweakResult(true, "Nagle and delayed ACKs are back to what they were.");
    }

    // ---- helpers ----

    private string? FindClassKey(AdapterInfo a)
    {
        foreach (var sub in _registry.GetSubKeyNames(ClassPath))
        {
            if (sub.Length != 4 || !sub.All(char.IsAsciiDigit)) continue;
            var path = $@"{ClassPath}\{sub}";
            if (string.Equals(_registry.GetString(path, "NetCfgInstanceId"), a.Id, StringComparison.OrdinalIgnoreCase)) return path;
        }
        return null;
    }

    private static List<string> Ipv4(IEnumerable<string> addresses) =>
        addresses.Where(s => IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork).ToList();

    private static List<string> Split(string s) => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static bool SameSet(IEnumerable<string> a, IEnumerable<string> b) =>
        a.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(b.OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal) && a.Any();

    private static string DescribeOriginalDns(TweakBackup b)
    {
        var servers = b.Original.GetValueOrDefault("servers") ?? "";
        return b.Original.GetValueOrDefault("static") == "1" ? $"set manually ({servers.Replace(",", ", ")})" : "automatic (from your router)";
    }

    private static string FirstLine(string error, string output)
    {
        var text = string.IsNullOrWhiteSpace(error) ? output : error;
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return string.IsNullOrEmpty(line) ? "Windows gave no reason." : line.Length > 240 ? line[..240] : line;
    }

    private static IReadOnlyList<TweakOption> DnsOptions() => DnsProviders.Select(p => new TweakOption(p.Key, p.Value.Label)).ToList();

    private sealed record TweakBackup(Dictionary<string, string?> Original, string Applied);

    private async Task<TweakBackup?> LoadBackupAsync(string id)
    {
        var json = await _settings.GetAsync("optimizer.backup." + id).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<TweakBackup>(json); }
        catch (JsonException) { return null; }
    }

    private Task SaveBackupAsync(string id, TweakBackup b) => _settings.SetAsync("optimizer.backup." + id, JsonSerializer.Serialize(b));

    private Task ClearBackupAsync(string id) => _settings.SetAsync("optimizer.backup." + id, "");

    // ---- descriptions (plain words, including what each tweak can not do) ----

    private static TweakInfo Info(string id, TweakStatus status, string current, string? detail, bool restart = false, IReadOnlyList<TweakOption>? options = null)
    {
        var t = Texts[id];
        return new TweakInfo(id, t.Title, t.What, t.Limits, t.Risk, status, current, detail, restart, t.Exact, options ?? []);
    }

    private static readonly IReadOnlyDictionary<string, (string Title, string What, string Limits, string Risk, string Exact)> Texts = new Dictionary<string, (string, string, string, string, string)>
    {
        [DnsId] = (
            "DNS server",
            "Chooses which server your computer asks to turn names like example.com into addresses. A faster or more reliable server makes pages and game logins start sooner.",
            "It does not reduce packet loss, ping to game servers or download speed; it only speeds up the name lookup before a connection starts. The server you pick sees the names you look up (read its privacy policy). Only the IPv4 servers of the active adapter change.",
            "Low. Company or school networks may need their own DNS to reach internal sites. Restore brings back the original servers.",
            "Runs Set-DnsClientServerAddress for the active adapter with the chosen servers, then Clear-DnsClientCache. Your original servers (or 'automatic') are saved first."),
        [NicPowerId] = (
            "Adapter power saving",
            "Stops Windows from switching the network adapter off to save power. That switch-off can cause short drops and reconnects, mostly on laptops and Wi-Fi.",
            "Fixes only drops caused by power saving. It does not help a weak signal, a bad cable or your provider's connection. It takes effect after the adapter is disabled and enabled again, or after a restart. The adapter uses slightly more power.",
            "Low. Restore puts the original registry value back (or removes the value if there was none).",
            "Sets the registry value PnPCapabilities (adds 0x18) under the adapter's key in HKLM\\SYSTEM\\CurrentControlSet\\Control\\Class\\{4d36e972-e325-11ce-bfc1-08002be10318}. The original is saved first."),
        [TcpAutoTuneId] = (
            "TCP auto-tuning",
            "Windows adjusts how much data may be in flight on a connection (the receive window). It is on by default and good. This puts it back to Normal if something turned it off or restricted it.",
            "If it is already Normal, nothing changes. ONYXNET never offers to turn it off, because that slows downloads on modern networks. It affects download speed on slow-latency links, not packet loss.",
            "Low. Restore sets the value that was there before.",
            "Runs Set-NetTCPSetting -SettingName Internet -AutoTuningLevelLocal Normal. The previous level is saved first."),
        [NagleId] = (
            "Nagle's algorithm (advanced)",
            "Turns off Nagle's algorithm and delayed ACKs for this adapter, so small TCP packets are sent right away instead of being bundled. This can lower delay for programs that send many small TCP messages.",
            "Most online games use UDP, which Nagle never touches, so for them it does nothing. It only helps TCP programs that don't already disable Nagle themselves, and the gain is usually a few milliseconds or less. It never reduces packet loss.",
            "Low to medium. More small packets are sent, which can slightly lower throughput on slow links. Restore removes the values.",
            "Sets TcpAckFrequency=1 and TCPNoDelay=1 under HKLM\\SYSTEM\\CurrentControlSet\\Services\\Tcpip\\Parameters\\Interfaces\\{adapter id}. The originals are saved first."),
        [FlushDnsId] = (
            "Clear DNS cache",
            "Clears this computer's list of remembered name lookups. Fixes sites that won't open because the cache still holds an old address.",
            "It does not speed anything up. The cache refills as you browse, so the first visit to each site may be a little slower. There is nothing to restore.",
            "None.",
            "Runs Clear-DnsClientCache."),
    };
}
