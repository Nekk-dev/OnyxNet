using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Network.Optimizer;

/// <summary>
/// The Windows network settings that are documented, reversible and can make a real difference. Each one reads its current state,
/// takes a snapshot of every affected setting first, stores the original value before changing anything, and can be put back.
/// Nothing is changed without administrator rights. Variable values reach PowerShell through environment variables, never as script text.
/// </summary>
public sealed class NetworkTweakService : INetworkTweaks
{
    public const string DnsId = "dns";
    public const string RxBufId = "rxbuf";
    public const string NicPowerId = "nicpower";
    public const string IfModId = "ifmod";
    public const string EeeId = "eee";
    public const string RssId = "rss";
    public const string TcpAutoTuneId = "tcpautotune";
    public const string NagleId = "nagle";
    public const string WifiBandId = "wifiband";
    public const string WifiRoamId = "wifiroam";
    public const string WifiBgScanId = "wifibgscan";
    public const string FlushDnsId = "flushdns";

    public static readonly IReadOnlyList<string> Order =
        [DnsId, RxBufId, NicPowerId, IfModId, EeeId, RssId, TcpAutoTuneId, NagleId, WifiBandId, WifiRoamId, WifiBgScanId, FlushDnsId];

    private const string ClassPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
    private const string InterfacesPath = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces";
    public const int PowerOffMask = 0x18;
    private const string SnapshotKey = "optimizer.snapshots";
    private const int MaxSnapshots = 10;
    private const int MaxReceiveBuffers = 2048;

    public static readonly IReadOnlyDictionary<string, (string Label, string[] Servers)> DnsProviders = new Dictionary<string, (string, string[])>
    {
        ["cloudflare"] = ("Cloudflare (1.1.1.1, 1.0.0.1)", ["1.1.1.1", "1.0.0.1"]),
        ["google"] = ("Google (8.8.8.8, 8.8.4.4)", ["8.8.8.8", "8.8.4.4"]),
        ["quad9"] = ("Quad9 (9.9.9.9, 149.112.112.112)", ["9.9.9.9", "149.112.112.112"]),
    };

    // Adapter settings that are plain on/off or numeric switches, found by their standard NDIS keyword.
    private static readonly IReadOnlyDictionary<string, string[]> KeywordTweaks = new Dictionary<string, string[]>
    {
        [IfModId] = ["*InterruptModeration"],
        [EeeId] = ["*EEE", "EnableGreenEthernet"],
        [RssId] = ["*RSS"],
        [RxBufId] = ["*ReceiveBuffers"],
    };

    // Wi-Fi driver settings (vendor specific names), found by display name; the value must be one the driver itself lists.
    private static readonly IReadOnlyDictionary<string, string[]> DisplayTweaks = new Dictionary<string, string[]>
    {
        [WifiBandId] = ["Preferred Band", "Band Preference"],
        [WifiRoamId] = ["Roaming Aggressiveness", "Roaming Sensitivity Level"],
        [WifiBgScanId] = ["BG Scan", "Background Scan"],
    };

    private static readonly string[] TcpLevels = ["Disabled", "HighlyRestricted", "Restricted", "Normal", "Experimental"];
    private static readonly Regex SmallNumber = new(@"^\d{1,7}$", RegexOptions.Compiled);

    private const string AdvancedScript =
        "$p = @(Get-NetAdapterAdvancedProperty -Name $env:ONYX_ADAPTER -AllProperties -ErrorAction Stop | ForEach-Object { [pscustomobject]@{ k=$_.RegistryKeyword; v=(@($_.RegistryValue) -join ','); dn=$_.DisplayName; dv=$_.DisplayValue; vdv=@($_.ValidDisplayValues); max=$_.NumericParameterMaxValue; min=$_.NumericParameterMinValue } }); " +
        "$s = $null; try { $x = Get-NetAdapterStatistics -Name $env:ONYX_ADAPTER -ErrorAction Stop; $s = [pscustomobject]@{ rd=$x.ReceivedDiscardedPackets; re=$x.ReceivedPacketErrors; od=$x.OutboundDiscardedPackets; oe=$x.OutboundPacketErrors } } catch { }; " +
        "ConvertTo-Json -InputObject ([pscustomobject]@{ adv=$p; stats=$s }) -Compress -Depth 4";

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

    // ---- what was read from the computer ----

    private sealed record AdvProp(string Keyword, string DisplayName, string DisplayValue, string Value, IReadOnlyList<string> ValidDisplay, long? Max, long? Min);
    private sealed record Counters(long RxDiscarded, long RxErrors, long TxDiscarded, long TxErrors);

    private sealed class Ctx
    {
        public AdapterInfo? Adapter;
        public IReadOnlyList<AdvProp>? Adv;     // null = could not be listed
        public Counters? Stats;
        public string? TcpLevel;                // null = could not be read
        public string? TcpError;
        public bool IsWireless => Adapter?.Type.Contains("Wireless", StringComparison.OrdinalIgnoreCase) == true;
    }

    private async Task<Ctx> BuildContextAsync(CancellationToken ct)
    {
        var ctx = new Ctx { Adapter = ActiveAdapter.Pick(_adapters.GetAdapters()) };
        if (ctx.Adapter is { } a)
        {
            var r = await _runner.RunPowerShellAsync(AdvancedScript, new Dictionary<string, string> { ["ONYX_ADAPTER"] = a.Name }, ct).ConfigureAwait(false);
            if (r.Ok) ParseAdvanced(r.Output, ctx);
        }
        var t = await _runner.RunPowerShellAsync("(Get-NetTCPSetting -SettingName Internet).AutoTuningLevelLocal", null, ct).ConfigureAwait(false);
        var level = t.Output.Trim();
        if (t.Ok && TcpLevels.Contains(level, StringComparer.OrdinalIgnoreCase)) ctx.TcpLevel = TcpLevels.First(l => l.Equals(level, StringComparison.OrdinalIgnoreCase));
        else ctx.TcpError = string.IsNullOrWhiteSpace(t.Error) ? "Get-NetTCPSetting returned no usable value." : t.Error;
        return ctx;
    }

    private static void ParseAdvanced(string json, Ctx ctx)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var list = new List<AdvProp>();
            if (root.TryGetProperty("adv", out var adv))
            {
                IEnumerable<JsonElement> items = adv.ValueKind == JsonValueKind.Array ? adv.EnumerateArray() : adv.ValueKind == JsonValueKind.Object ? [adv] : [];
                foreach (var e in items)
                {
                    var valid = new List<string>();
                    if (e.TryGetProperty("vdv", out var v))
                    {
                        if (v.ValueKind == JsonValueKind.Array) foreach (var x in v.EnumerateArray()) { if (x.GetString() is { } s) valid.Add(s); }
                        else if (v.ValueKind == JsonValueKind.String && v.GetString() is { } one) valid.Add(one);
                    }
                    list.Add(new AdvProp(Str(e, "k"), Str(e, "dn"), Str(e, "dv"), Str(e, "v"), valid, Num(e, "max"), Num(e, "min")));
                }
            }
            ctx.Adv = list;
            if (root.TryGetProperty("stats", out var st) && st.ValueKind == JsonValueKind.Object)
                ctx.Stats = new Counters(Num(st, "rd") ?? 0, Num(st, "re") ?? 0, Num(st, "od") ?? 0, Num(st, "oe") ?? 0);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { ctx.Adv = null; }
    }

    private static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : p.ValueKind == JsonValueKind.Number ? p.ToString() : "";

    private static long? Num(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var p)) return null;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var n)) return n;
        return p.ValueKind == JsonValueKind.String && long.TryParse(p.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : null;
    }

    private static AdvProp? FindKeyword(Ctx ctx, string id) =>
        ctx.Adv is null ? null : KeywordTweaks[id].Select(k => ctx.Adv.FirstOrDefault(p => p.Keyword.Equals(k, StringComparison.OrdinalIgnoreCase))).FirstOrDefault(p => p is not null);

    private static AdvProp? FindDisplay(Ctx ctx, string id) =>
        ctx.Adv?.FirstOrDefault(p => p.DisplayName.Length > 0 && DisplayTweaks[id].Any(n => p.DisplayName.Contains(n, StringComparison.OrdinalIgnoreCase)));

    // ---- reading ----

    public async Task<IReadOnlyList<TweakInfo>> ReadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var ctx = await BuildContextAsync(ct).ConfigureAwait(false);
            var list = new List<TweakInfo>();
            foreach (var id in Order) list.Add(await ReadOneAsync(id, ctx).ConfigureAwait(false));
            return list;
        }
        finally { _gate.Release(); }
    }

    private Task<TweakInfo> ReadOneAsync(string id, Ctx ctx) => id switch
    {
        DnsId => ReadDnsAsync(ctx),
        NicPowerId => ReadNicPowerAsync(ctx),
        TcpAutoTuneId => ReadTcpAsync(ctx),
        NagleId => ReadNagleAsync(ctx),
        FlushDnsId => Task.FromResult(Info(FlushDnsId, TweakStatus.Available, "Action, not a setting", null)),
        RxBufId => ReadRxBufAsync(ctx),
        _ when KeywordTweaks.ContainsKey(id) => ReadKeywordAsync(id, ctx),
        _ => ReadDisplayAsync(id, ctx),
    };

    private static TweakInfo NoAdapter(string id) => Info(id, TweakStatus.NotApplicable, "No active adapter", "No adapter with an internet connection was found.");

    private async Task<TweakInfo> ReadDnsAsync(Ctx ctx)
    {
        if (ctx.Adapter is not { } a) return NoAdapter(DnsId);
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

    private async Task<TweakInfo> ReadNicPowerAsync(Ctx ctx)
    {
        if (ctx.Adapter is not { } a) return NoAdapter(NicPowerId);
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

    private async Task<TweakInfo> ReadTcpAsync(Ctx ctx)
    {
        if (ctx.TcpLevel is not { } level)
            return Info(TcpAutoTuneId, TweakStatus.Unknown, "Could not be read", ctx.TcpError);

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

    private async Task<TweakInfo> ReadNagleAsync(Ctx ctx)
    {
        if (ctx.Adapter is not { } a) return NoAdapter(NagleId);
        var path = $@"{InterfacesPath}\{a.Id}";
        var off = _registry.GetDword(path, "TcpAckFrequency") == 1 && _registry.GetDword(path, "TCPNoDelay") == 1;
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

    private static TweakInfo? AdvancedGate(string id, Ctx ctx, bool wifiOnly)
    {
        if (ctx.Adapter is null) return NoAdapter(id);
        if (wifiOnly && !ctx.IsWireless) return Info(id, TweakStatus.NotApplicable, "Not a Wi-Fi adapter", "The active connection is not Wi-Fi.");
        if (ctx.Adv is null) return Info(id, TweakStatus.Unknown, "Could not be read", "Windows could not list the adapter's advanced settings (the driver may not allow it).");
        return null;
    }

    private async Task<TweakInfo> ReadKeywordAsync(string id, Ctx ctx)
    {
        if (AdvancedGate(id, ctx, false) is { } gate) return gate;
        var p = FindKeyword(ctx, id);
        if (p is null) return Info(id, TweakStatus.NotApplicable, "Not offered by this adapter's driver", "This adapter's driver has no such setting.");

        var target = id == RssId ? "1" : "0";
        var current = $"{p.DisplayName} = {p.DisplayValue} (registry value {p.Value})";
        var exact = $"Runs Set-NetAdapterAdvancedProperty -Name '{ctx.Adapter!.Name}' -RegistryKeyword {p.Keyword} -RegistryValue {target} -NoRestart.";
        var optimal = p.Value == target;

        var backup = await LoadBackupAsync(id).ConfigureAwait(false);
        if (backup is not null)
        {
            if (p.Value == backup.Applied) return Info(id, TweakStatus.Applied, current, $"Original value: {backup.Original.GetValueOrDefault("value")}", restart: true, exact: exact);
            await ClearBackupAsync(id).ConfigureAwait(false);
        }
        return optimal
            ? Info(id, TweakStatus.AlreadyOptimal, current, null, exact: exact)
            : Info(id, TweakStatus.Available, current, null, restart: true, exact: exact);
    }

    private async Task<TweakInfo> ReadRxBufAsync(Ctx ctx)
    {
        if (AdvancedGate(RxBufId, ctx, false) is { } gate) return gate;
        var p = FindKeyword(ctx, RxBufId);
        if (p is null || !long.TryParse(p.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cur) || p.Max is not { } max)
            return Info(RxBufId, TweakStatus.NotApplicable, "Not offered by this adapter's driver", "This adapter's driver does not list receive buffers with a maximum.");

        var target = ReceiveBufferTarget(cur, max);
        var discards = ctx.Stats is { } s ? $"The adapter has discarded {s.RxDiscarded:N0} received packet(s) and counted {s.RxErrors:N0} receive error(s) since the last restart." : "The adapter's drop counters could not be read.";
        var current = $"{p.DisplayName} = {cur:N0} (largest allowed {max:N0})";
        var exact = $"Runs Set-NetAdapterAdvancedProperty -Name '{ctx.Adapter!.Name}' -RegistryKeyword {p.Keyword} -RegistryValue {target} -NoRestart.";

        var backup = await LoadBackupAsync(RxBufId).ConfigureAwait(false);
        if (backup is not null)
        {
            if (p.Value == backup.Applied) return Info(RxBufId, TweakStatus.Applied, current, $"Original value: {backup.Original.GetValueOrDefault("value")}. {discards}", restart: true, exact: exact);
            await ClearBackupAsync(RxBufId).ConfigureAwait(false);
        }
        if (target <= cur) return Info(RxBufId, TweakStatus.AlreadyOptimal, current, "The buffers are already large. " + discards, exact: exact);
        if (ctx.Stats is { RxDiscarded: 0, RxErrors: 0 })
            return Info(RxBufId, TweakStatus.AlreadyOptimal, current, "No received packets were discarded, so larger buffers would not help. " + discards, exact: exact);
        return Info(RxBufId, TweakStatus.Available, current, $"Would raise it to {target:N0}. {discards}", restart: true, exact: exact);
    }

    private static long ReceiveBufferTarget(long current, long max) => Math.Min(Math.Min(max, MaxReceiveBuffers), Math.Max(current * 2, 512));

    private async Task<TweakInfo> ReadDisplayAsync(string id, Ctx ctx)
    {
        if (AdvancedGate(id, ctx, true) is { } gate) return gate;
        var p = FindDisplay(ctx, id);
        if (p is null || p.ValidDisplay.Count == 0)
            return Info(id, TweakStatus.NotApplicable, "Not offered by this Wi-Fi driver", "This Wi-Fi driver has no such setting (Intel drivers usually do; others often don't).");

        var options = p.ValidDisplay.Select(v => new TweakOption(v, v)).ToList();
        var current = $"{p.DisplayName} = {p.DisplayValue}";
        var exact = $"Runs Set-NetAdapterAdvancedProperty -Name '{ctx.Adapter!.Name}' -DisplayName '{p.DisplayName}' -DisplayValue <the value you choose> -NoRestart.";

        var backup = await LoadBackupAsync(id).ConfigureAwait(false);
        if (backup is not null)
        {
            if (p.DisplayValue == backup.Applied) return Info(id, TweakStatus.Applied, current, $"Original value: {backup.Original.GetValueOrDefault("value")}", restart: true, options: options, exact: exact);
            await ClearBackupAsync(id).ConfigureAwait(false);
        }
        return Info(id, TweakStatus.Available, current, "Pick a value, apply it, then run the test again to see whether it changed anything.", restart: true, options: options, exact: exact);
    }

    // ---- applying ----

    public async Task<TweakResult> ApplyAsync(string id, string? option, CancellationToken ct = default)
    {
        if (!Order.Contains(id)) return new TweakResult(false, "Unknown tweak.");
        if (!_isAdministrator()) return new TweakResult(false, "Administrator rights are needed to change network settings. Restart ONYXNET as administrator first.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var ctx = await BuildContextAsync(ct).ConfigureAwait(false);
            if (id == DnsId && (option is null || !DnsProviders.ContainsKey(option))) return new TweakResult(false, "Choose one of the listed DNS providers.");
            if (DisplayTweaks.ContainsKey(id) && (FindDisplay(ctx, id) is not { } dp || option is null || !dp.ValidDisplay.Contains(option)))
                return new TweakResult(false, "Choose one of the values the driver lists.");
            string? snapshotNote = null;
            if (id != FlushDnsId)
            {
                try { await SaveSnapshotAsync(ctx, "Before: " + Texts[id].Title).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { snapshotNote = " (the automatic snapshot could not be saved)"; _log.LogWarning(ex, "Snapshot failed"); }
            }
            var result = id switch
            {
                DnsId => await ApplyDnsAsync(ctx, option, ct).ConfigureAwait(false),
                NicPowerId => await ApplyNicPowerAsync(ctx).ConfigureAwait(false),
                TcpAutoTuneId => await ApplyTcpAsync(ctx, ct).ConfigureAwait(false),
                NagleId => await ApplyNagleAsync(ctx).ConfigureAwait(false),
                FlushDnsId => await ApplyFlushAsync(ct).ConfigureAwait(false),
                RxBufId or IfModId or EeeId or RssId => await ApplyKeywordAsync(id, ctx, ct).ConfigureAwait(false),
                _ => await ApplyDisplayAsync(id, ctx, option, ct).ConfigureAwait(false),
            };
            _log.LogInformation("Network tweak {Id} apply: {Success} {Message}", id, result.Success, result.Message);
            return snapshotNote is null ? result : result with { Message = result.Message + snapshotNote };
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or PlatformNotSupportedException)
        {
            _log.LogWarning(ex, "Network tweak {Id} failed", id);
            return new TweakResult(false, $"Windows refused the change: {ex.Message}");
        }
        finally { _gate.Release(); }
    }

    private async Task<TweakResult> ApplyDnsAsync(Ctx ctx, string? option, CancellationToken ct)
    {
        if (ctx.Adapter is not { } a) return new TweakResult(false, "No active adapter was found.");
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

    private async Task<TweakResult> ApplyNicPowerAsync(Ctx ctx)
    {
        if (ctx.Adapter is not { } a) return new TweakResult(false, "No active adapter was found.");
        var key = FindClassKey(a);
        if (key is null) return new TweakResult(false, "This adapter has no power-management setting.");

        var cur = _registry.GetDword(key, "PnPCapabilities");
        await SaveBackupAsync(NicPowerId, new TweakBackup(new Dictionary<string, string?> { ["value"] = cur?.ToString(CultureInfo.InvariantCulture) }, "")).ConfigureAwait(false);
        _registry.SetDword(key, "PnPCapabilities", (cur ?? 0) | PowerOffMask);
        return new TweakResult(true, $"Windows may no longer switch {a.Name} off. It takes effect after the adapter is restarted or after a restart of Windows.");
    }

    private async Task<TweakResult> ApplyTcpAsync(Ctx ctx, CancellationToken ct)
    {
        if (ctx.TcpLevel is not { } level) return new TweakResult(false, "The current value could not be read, so nothing was changed.");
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

    private async Task<TweakResult> ApplyNagleAsync(Ctx ctx)
    {
        if (ctx.Adapter is not { } a) return new TweakResult(false, "No active adapter was found.");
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

    private async Task<TweakResult> ApplyKeywordAsync(string id, Ctx ctx, CancellationToken ct)
    {
        if (ctx.Adapter is not { } a) return new TweakResult(false, "No active adapter was found.");
        if (ctx.Adv is null) return new TweakResult(false, "The adapter's advanced settings could not be read, so nothing was changed.");
        var p = FindKeyword(ctx, id);
        if (p is null) return new TweakResult(false, "This adapter's driver does not offer this setting.");

        string target;
        if (id == RxBufId)
        {
            if (!long.TryParse(p.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cur) || p.Max is not { } max) return new TweakResult(false, "The current buffer size could not be read.");
            var t = ReceiveBufferTarget(cur, max);
            if (t <= cur) return new TweakResult(true, "The buffers are already as large as ONYXNET would set them. Nothing changed.");
            if (ctx.Stats is { RxDiscarded: 0, RxErrors: 0 }) return new TweakResult(false, "The adapter has discarded no received packets, so larger buffers would not help. Nothing changed.");
            target = t.ToString(CultureInfo.InvariantCulture);
        }
        else target = id == RssId ? "1" : "0";

        if (p.Value == target) return new TweakResult(true, "Already set. Nothing changed.");
        await SaveBackupAsync(id, new TweakBackup(new Dictionary<string, string?> { ["keyword"] = p.Keyword, ["value"] = p.Value }, target)).ConfigureAwait(false);
        var r = await SetKeywordAsync(a, p.Keyword, target, ct).ConfigureAwait(false);
        if (!r.Ok)
        {
            await ClearBackupAsync(id).ConfigureAwait(false);
            return new TweakResult(false, $"The setting was not changed: {FirstLine(r.Error, r.Output)}");
        }
        return new TweakResult(true, $"{p.DisplayName} changed from {p.Value} to {target}. It takes effect after the adapter is restarted (use 'Restart adapter') or after a restart of Windows.");
    }

    private async Task<TweakResult> ApplyDisplayAsync(string id, Ctx ctx, string? option, CancellationToken ct)
    {
        if (ctx.Adapter is not { } a) return new TweakResult(false, "No active adapter was found.");
        if (!ctx.IsWireless) return new TweakResult(false, "The active connection is not Wi-Fi.");
        var p = FindDisplay(ctx, id);
        if (p is null) return new TweakResult(false, "This Wi-Fi driver does not offer this setting.");
        if (option is null || !p.ValidDisplay.Contains(option)) return new TweakResult(false, "Choose one of the values the driver lists.");
        if (option == p.DisplayValue) return new TweakResult(true, "Already set. Nothing changed.");

        await SaveBackupAsync(id, new TweakBackup(new Dictionary<string, string?> { ["displayName"] = p.DisplayName, ["value"] = p.DisplayValue }, option)).ConfigureAwait(false);
        var r = await SetDisplayAsync(a, p.DisplayName, option, ct).ConfigureAwait(false);
        if (!r.Ok)
        {
            await ClearBackupAsync(id).ConfigureAwait(false);
            return new TweakResult(false, $"The setting was not changed: {FirstLine(r.Error, r.Output)}");
        }
        return new TweakResult(true, $"{p.DisplayName} changed from '{p.DisplayValue}' to '{option}'. It takes effect after the adapter is restarted (use 'Restart adapter') or after a restart of Windows.");
    }

    private Task<CommandResult> SetKeywordAsync(AdapterInfo a, string keyword, string value, CancellationToken ct) =>
        _runner.RunPowerShellAsync("Set-NetAdapterAdvancedProperty -Name $env:ONYX_ADAPTER -RegistryKeyword $env:ONYX_KEY -RegistryValue $env:ONYX_VALUE -NoRestart",
            new Dictionary<string, string> { ["ONYX_ADAPTER"] = a.Name, ["ONYX_KEY"] = keyword, ["ONYX_VALUE"] = value }, ct);

    private Task<CommandResult> SetDisplayAsync(AdapterInfo a, string displayName, string value, CancellationToken ct) =>
        _runner.RunPowerShellAsync("Set-NetAdapterAdvancedProperty -Name $env:ONYX_ADAPTER -DisplayName $env:ONYX_DNAME -DisplayValue $env:ONYX_DVALUE -NoRestart",
            new Dictionary<string, string> { ["ONYX_ADAPTER"] = a.Name, ["ONYX_DNAME"] = displayName, ["ONYX_DVALUE"] = value }, ct);

    // ---- restoring ----

    public async Task<TweakResult> RevertAsync(string id, CancellationToken ct = default)
    {
        if (!_isAdministrator()) return new TweakResult(false, "Administrator rights are needed to restore network settings. Restart ONYXNET as administrator first.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (id == FlushDnsId) return new TweakResult(true, "Nothing to restore: the DNS cache simply refills.");
            if (!Order.Contains(id)) return new TweakResult(false, "Unknown tweak.");
            var backup = await LoadBackupAsync(id).ConfigureAwait(false);
            if (backup is null) return new TweakResult(false, "ONYXNET holds no saved original for this setting, so it will not guess one.");

            var ctx = await BuildContextAsync(ct).ConfigureAwait(false);
            var result = await RestoreStateAsync(id, ctx, backup.Original, ct).ConfigureAwait(false);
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

    /// <summary>Writes a saved original state back. Every value is validated here, because it may come from an imported file.</summary>
    private async Task<TweakResult> RestoreStateAsync(string id, Ctx ctx, IReadOnlyDictionary<string, string?> state, CancellationToken ct)
    {
        switch (id)
        {
            case DnsId: return await RestoreDnsAsync(ctx, state, ct).ConfigureAwait(false);
            case NicPowerId: return RestoreNicPower(ctx, state);
            case TcpAutoTuneId: return await RestoreTcpAsync(state, ct).ConfigureAwait(false);
            case NagleId: return RestoreNagle(ctx, state);
            case var k when KeywordTweaks.ContainsKey(k): return await RestoreKeywordAsync(k, ctx, state, ct).ConfigureAwait(false);
            case var w when DisplayTweaks.ContainsKey(w): return await RestoreDisplayAsync(w, ctx, state, ct).ConfigureAwait(false);
            default: return new TweakResult(false, "Unknown tweak.");
        }
    }

    private async Task<TweakResult> RestoreDnsAsync(Ctx ctx, IReadOnlyDictionary<string, string?> s, CancellationToken ct)
    {
        if (ctx.Adapter is not { } a) return new TweakResult(false, "No active adapter was found. Connect to the network the change was made on, then restore.");
        var wasStatic = s.GetValueOrDefault("static") == "1";
        var servers = Split(s.GetValueOrDefault("servers") ?? "");
        if (wasStatic && (servers.Count is 0 or > 4 || servers.Any(x => !IPAddress.TryParse(x, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)))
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

    private TweakResult RestoreNicPower(Ctx ctx, IReadOnlyDictionary<string, string?> s)
    {
        if (ctx.Adapter is not { } a) return new TweakResult(false, "No active adapter was found.");
        var key = FindClassKey(a);
        if (key is null) return new TweakResult(false, "The adapter's registry key was not found.");
        var v = s.GetValueOrDefault("value");
        if (v is null) _registry.DeleteValue(key, "PnPCapabilities");
        else if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) && i >= 0) _registry.SetDword(key, "PnPCapabilities", i);
        else return new TweakResult(false, "The saved value is not valid, so nothing was changed.");
        return new TweakResult(true, "Power management is back to what it was. It takes effect after the adapter is restarted or after a restart of Windows.");
    }

    private async Task<TweakResult> RestoreTcpAsync(IReadOnlyDictionary<string, string?> s, CancellationToken ct)
    {
        var level = s.GetValueOrDefault("level");
        var match = TcpLevels.FirstOrDefault(l => l.Equals(level, StringComparison.OrdinalIgnoreCase));
        if (match is null) return new TweakResult(false, "The saved value is not valid, so nothing was changed.");
        var r = await _runner.RunPowerShellAsync("Set-NetTCPSetting -SettingName Internet -AutoTuningLevelLocal $env:ONYX_VALUE",
            new Dictionary<string, string> { ["ONYX_VALUE"] = match }, ct).ConfigureAwait(false);
        return r.Ok ? new TweakResult(true, $"Auto-tuning is back to {match}.") : new TweakResult(false, $"Auto-tuning was not restored: {FirstLine(r.Error, r.Output)}");
    }

    private TweakResult RestoreNagle(Ctx ctx, IReadOnlyDictionary<string, string?> s)
    {
        if (ctx.Adapter is not { } a) return new TweakResult(false, "No active adapter was found.");
        var path = $@"{InterfacesPath}\{a.Id}";
        foreach (var name in new[] { "TcpAckFrequency", "TCPNoDelay" })
        {
            var v = s.GetValueOrDefault(name);
            if (v is null) _registry.DeleteValue(path, name);
            else if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) && i >= 0) _registry.SetDword(path, name, i);
            else return new TweakResult(false, "The saved value is not valid, so nothing was changed.");
        }
        return new TweakResult(true, "Nagle and delayed ACKs are back to what they were.");
    }

    private async Task<TweakResult> RestoreKeywordAsync(string id, Ctx ctx, IReadOnlyDictionary<string, string?> s, CancellationToken ct)
    {
        if (ctx.Adapter is not { } a) return new TweakResult(false, "No active adapter was found.");
        var keyword = s.GetValueOrDefault("keyword");
        var value = s.GetValueOrDefault("value");
        if (keyword is null || !KeywordTweaks[id].Contains(keyword, StringComparer.OrdinalIgnoreCase) || value is null || !SmallNumber.IsMatch(value))
            return new TweakResult(false, "The saved value is not valid, so nothing was changed.");
        if (ctx.Adv is null || ctx.Adv.All(p => !p.Keyword.Equals(keyword, StringComparison.OrdinalIgnoreCase)))
            return new TweakResult(false, "This adapter's driver no longer offers that setting, so nothing was changed.");
        var r = await SetKeywordAsync(a, keyword, value, ct).ConfigureAwait(false);
        return r.Ok
            ? new TweakResult(true, $"{keyword} is back to {value}. It takes effect after the adapter is restarted or after a restart of Windows.")
            : new TweakResult(false, $"The setting was not restored: {FirstLine(r.Error, r.Output)}");
    }

    private async Task<TweakResult> RestoreDisplayAsync(string id, Ctx ctx, IReadOnlyDictionary<string, string?> s, CancellationToken ct)
    {
        if (ctx.Adapter is not { } a) return new TweakResult(false, "No active adapter was found.");
        var name = s.GetValueOrDefault("displayName");
        var value = s.GetValueOrDefault("value");
        var prop = ctx.Adv?.FirstOrDefault(p => p.DisplayName == name && DisplayTweaks[id].Any(n => p.DisplayName.Contains(n, StringComparison.OrdinalIgnoreCase)));
        if (prop is null || value is null || !prop.ValidDisplay.Contains(value))
            return new TweakResult(false, "The saved value is not one this Wi-Fi driver lists, so nothing was changed.");
        var r = await SetDisplayAsync(a, prop.DisplayName, value, ct).ConfigureAwait(false);
        return r.Ok
            ? new TweakResult(true, $"{prop.DisplayName} is back to '{value}'. It takes effect after the adapter is restarted or after a restart of Windows.")
            : new TweakResult(false, $"The setting was not restored: {FirstLine(r.Error, r.Output)}");
    }

    // ---- snapshots, restore point, adapter restart ----

    public async Task<IReadOnlyList<SettingsSnapshot>> ListSnapshotsAsync(CancellationToken ct = default) => await LoadSnapshotsAsync().ConfigureAwait(false);

    public async Task<SettingsSnapshot> CreateSnapshotAsync(string label, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var ctx = await BuildContextAsync(ct).ConfigureAwait(false);
            return await SaveSnapshotAsync(ctx, string.IsNullOrWhiteSpace(label) ? "Manual snapshot" : label.Trim()).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<SettingsSnapshot> SaveSnapshotAsync(Ctx ctx, string label)
    {
        var snapshot = Capture(ctx, label);
        var all = (await LoadSnapshotsAsync().ConfigureAwait(false)).ToList();
        all.Insert(0, snapshot);
        var docs = all.Take(MaxSnapshots).Select(SnapshotFile.Serialize).ToList();
        await _settings.SetAsync(SnapshotKey, JsonSerializer.Serialize(docs)).ConfigureAwait(false);
        return snapshot;
    }

    private async Task<IReadOnlyList<SettingsSnapshot>> LoadSnapshotsAsync()
    {
        var json = await _settings.GetAsync(SnapshotKey).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var docs = JsonSerializer.Deserialize<List<string>>(json) ?? [];
            return docs.Select(d => SnapshotFile.TryParse(d, out _)).Where(s => s is not null).Select(s => s!).ToList();
        }
        catch (JsonException) { return []; }
    }

    private SettingsSnapshot Capture(Ctx ctx, string label)
    {
        var tweaks = new Dictionary<string, IReadOnlyDictionary<string, string?>>();
        if (ctx.Adapter is { } a)
        {
            var servers = Ipv4(a.DnsServers);
            tweaks[DnsId] = new Dictionary<string, string?>
            {
                ["static"] = string.IsNullOrWhiteSpace(_registry.GetString($@"{InterfacesPath}\{a.Id}", "NameServer")) ? "0" : "1",
                ["servers"] = string.Join(",", servers),
            };
            if (FindClassKey(a) is { } key)
                tweaks[NicPowerId] = new Dictionary<string, string?> { ["value"] = _registry.GetDword(key, "PnPCapabilities")?.ToString(CultureInfo.InvariantCulture) };
            var path = $@"{InterfacesPath}\{a.Id}";
            tweaks[NagleId] = new Dictionary<string, string?>
            {
                ["TcpAckFrequency"] = _registry.GetDword(path, "TcpAckFrequency")?.ToString(CultureInfo.InvariantCulture),
                ["TCPNoDelay"] = _registry.GetDword(path, "TCPNoDelay")?.ToString(CultureInfo.InvariantCulture),
            };
            if (ctx.Adv is not null)
            {
                foreach (var id in KeywordTweaks.Keys)
                    if (FindKeyword(ctx, id) is { } p) tweaks[id] = new Dictionary<string, string?> { ["keyword"] = p.Keyword, ["value"] = p.Value };
                if (ctx.IsWireless)
                    foreach (var id in DisplayTweaks.Keys)
                        if (FindDisplay(ctx, id) is { } p) tweaks[id] = new Dictionary<string, string?> { ["displayName"] = p.DisplayName, ["value"] = p.DisplayValue };
            }
        }
        if (ctx.TcpLevel is { } level) tweaks[TcpAutoTuneId] = new Dictionary<string, string?> { ["level"] = level };
        return new SettingsSnapshot(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, label, ctx.Adapter?.Id ?? "", ctx.Adapter?.Name ?? "", tweaks);
    }

    public async Task<TweakResult> RestoreSnapshotAsync(SettingsSnapshot snapshot, CancellationToken ct = default)
    {
        if (!_isAdministrator()) return new TweakResult(false, "Administrator rights are needed to restore network settings. Restart ONYXNET as administrator first.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var ctx = await BuildContextAsync(ct).ConfigureAwait(false);
            if (ctx.Adapter is null) return new TweakResult(false, "No active adapter was found. Connect to the network the snapshot was taken on.");
            if (!string.Equals(ctx.Adapter.Id, snapshot.AdapterId, StringComparison.OrdinalIgnoreCase))
                return new TweakResult(false, $"This snapshot belongs to a different adapter ('{snapshot.AdapterName}'). Settings are per adapter, so ONYXNET will not apply them to '{ctx.Adapter.Name}'.");

            try { await SaveSnapshotAsync(ctx, "Before restoring: " + snapshot.Label).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Snapshot before restore failed"); }

            var done = new List<string>();
            var failed = new List<string>();
            foreach (var id in Order.Where(snapshot.Tweaks.ContainsKey))
            {
                var r = await RestoreStateAsync(id, ctx, snapshot.Tweaks[id], ct).ConfigureAwait(false);
                if (r.Success) { done.Add(Texts[id].Title); await ClearBackupAsync(id).ConfigureAwait(false); }
                else failed.Add($"{Texts[id].Title}: {r.Message}");
            }
            _log.LogInformation("Snapshot restore: {Done} restored, {Failed} failed", done.Count, failed.Count);
            return failed.Count == 0
                ? new TweakResult(true, $"Restored {done.Count} setting(s) from \"{snapshot.Label}\". Adapter settings take effect after the adapter is restarted.")
                : new TweakResult(false, $"Restored {done.Count} setting(s); {failed.Count} could not be restored. " + string.Join(" ", failed));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or PlatformNotSupportedException)
        {
            return new TweakResult(false, $"Windows refused the change: {ex.Message}");
        }
        finally { _gate.Release(); }
    }

    public async Task<TweakResult> CreateRestorePointAsync(CancellationToken ct = default)
    {
        if (!_isAdministrator()) return new TweakResult(false, "Administrator rights are needed to create a restore point. Restart ONYXNET as administrator first.");
        var r = await _runner.RunPowerShellAsync("Checkpoint-Computer -Description 'ONYXNET before network changes' -RestorePointType MODIFY_SETTINGS", null, ct).ConfigureAwait(false);
        return r.Ok
            ? new TweakResult(true, "A System Restore point was created. You can use it from Windows (Create a restore point > System Restore).")
            : new TweakResult(false, $"Windows did not create a restore point: {FirstLine(r.Error, r.Output)} (System Protection must be on for the system drive, and Windows allows one automatic restore point per 24 hours.)");
    }

    public async Task<TweakResult> RestartAdapterAsync(CancellationToken ct = default)
    {
        if (!_isAdministrator()) return new TweakResult(false, "Administrator rights are needed to restart the adapter. Restart ONYXNET as administrator first.");
        var a = ActiveAdapter.Pick(_adapters.GetAdapters());
        if (a is null) return new TweakResult(false, "No active adapter was found.");
        var r = await _runner.RunPowerShellAsync("Restart-NetAdapter -Name $env:ONYX_ADAPTER", new Dictionary<string, string> { ["ONYX_ADAPTER"] = a.Name }, ct).ConfigureAwait(false);
        return r.Ok ? new TweakResult(true, $"{a.Name} was restarted. The connection may take a few seconds to return.") : new TweakResult(false, $"The adapter was not restarted: {FirstLine(r.Error, r.Output)}");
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

    private static TweakInfo Info(string id, TweakStatus status, string current, string? detail, bool restart = false, IReadOnlyList<TweakOption>? options = null, string? exact = null)
    {
        var t = Texts[id];
        return new TweakInfo(id, t.Title, t.What, t.Limits, t.Risk, status, current, detail, restart, exact ?? t.Exact, options ?? []);
    }

    public static readonly IReadOnlyDictionary<string, (string Title, string What, string Limits, string Risk, string Exact)> Texts = new Dictionary<string, (string, string, string, string, string)>
    {
        [DnsId] = (
            "DNS server",
            "Chooses which server your computer asks to turn names like example.com into addresses. A faster or more reliable server makes pages and game logins start sooner.",
            "It does not reduce packet loss, ping to game servers or download speed; it only speeds up the name lookup before a connection starts. The server you pick sees the names you look up (read its privacy policy). Only the IPv4 servers of the active adapter change.",
            "Low. Company or school networks may need their own DNS to reach internal sites. Restore brings back the original servers.",
            "Runs Set-DnsClientServerAddress for the active adapter with the chosen servers, then Clear-DnsClientCache. Your original servers (or 'automatic') are saved first."),
        [RxBufId] = (
            "Adapter receive buffers",
            "If the adapter's receive buffers fill up before Windows collects the packets, the adapter drops them. Raising the buffers is the one adapter setting that directly addresses packets lost inside this PC. ONYXNET offers it only when the adapter has counted discarded packets.",
            "It cannot fix loss on the cable, in Wi-Fi or at your provider, and it does nothing when the counters show no discarded packets. More buffers use a little more memory. It takes effect after the adapter is restarted.",
            "Low. Restore puts the previous value back.",
            "Runs Set-NetAdapterAdvancedProperty for the receive-buffer setting. The original is saved first."),
        [NicPowerId] = (
            "Adapter power saving",
            "Stops Windows from switching the network adapter off to save power. That switch-off can cause short drops and reconnects, mostly on laptops and Wi-Fi.",
            "Fixes only drops caused by power saving. It does not help a weak signal, a bad cable or your provider's connection. It takes effect after the adapter is restarted or after a restart of Windows. The adapter uses slightly more power.",
            "Low. Restore puts the original registry value back (or removes the value if there was none).",
            "Sets the registry value PnPCapabilities (adds 0x18) under the adapter's key in HKLM\\SYSTEM\\CurrentControlSet\\Control\\Class\\{4d36e972-e325-11ce-bfc1-08002be10318}. The original is saved first."),
        [IfModId] = (
            "Interrupt moderation (advanced)",
            "The adapter normally batches incoming packets and interrupts the processor once per batch to save CPU. Turning it off delivers each packet at once, which Microsoft lists as the setting for the lowest latency.",
            "The gain is small (usually well under a millisecond) and it does not reduce packet loss. It uses more CPU, especially during fast downloads. Many drivers have finer levels (such as 'Medium') that are a better compromise; ONYXNET only switches the standard on/off setting.",
            "Low to medium: higher CPU use under load. Restore puts the original back.",
            "Runs Set-NetAdapterAdvancedProperty for *InterruptModeration. The original is saved first."),
        [EeeId] = (
            "Energy-Efficient / Green Ethernet (advanced)",
            "Lets the wired link go into a low-power sleep between packets. Waking it can add a short delay, and with some switches or routers it makes the link drop and renegotiate. Turning it off keeps the link awake.",
            "Only relevant for wired adapters whose driver offers it, and only if you see short dropouts or latency spikes on a cable. It does nothing for Wi-Fi and uses a little more power. No manufacturer publishes a measurement of the effect; it is a commonly reported fix for link flapping, not a guarantee.",
            "Low. Restore puts the original back.",
            "Runs Set-NetAdapterAdvancedProperty for *EEE (or EnableGreenEthernet). The original is saved first."),
        [RssId] = (
            "Receive-side scaling (RSS)",
            "Spreads the work of receiving packets over several processor cores. It is on by default; if it was turned off, one core handles all incoming traffic and can fall behind at high speeds, which shows up as drops and latency under load. This turns it back on.",
            "Does nothing if it is already on, and on slower connections one core is enough anyway. It is no fix for loss outside this PC. It takes effect after the adapter is restarted.",
            "Low. Restore puts the original back.",
            "Runs Set-NetAdapterAdvancedProperty for *RSS. The original is saved first."),
        [TcpAutoTuneId] = (
            "TCP auto-tuning",
            "Windows adjusts how much data may be in flight on a connection (the receive window). It is on by default and good. This puts it back to Normal if something turned it off or restricted it.",
            "If it is already Normal, nothing changes. ONYXNET never offers to turn it off, because that slows downloads on modern networks. It affects download speed on high-latency links, not packet loss.",
            "Low. Restore sets the value that was there before.",
            "Runs Set-NetTCPSetting -SettingName Internet -AutoTuningLevelLocal Normal. The previous level is saved first."),
        [NagleId] = (
            "Nagle's algorithm (advanced)",
            "Turns off Nagle's algorithm and delayed ACKs for this adapter, so small TCP packets are sent right away instead of being bundled. This can lower delay for programs that send many small TCP messages.",
            "Most online games use UDP, which Nagle never touches, so for them it does nothing. It only helps TCP programs that don't already disable Nagle themselves, and the gain is usually a few milliseconds or less. It never reduces packet loss.",
            "Low to medium. More small packets are sent, which can slightly lower throughput on slow links. Restore removes the values.",
            "Sets TcpAckFrequency=1 and TCPNoDelay=1 under HKLM\\SYSTEM\\CurrentControlSet\\Services\\Tcpip\\Parameters\\Interfaces\\{adapter id}. The originals are saved first."),
        [WifiBandId] = (
            "Wi-Fi preferred band",
            "Tells the Wi-Fi adapter which band to join when your router offers several. 5 GHz is usually faster and less crowded than 2.4 GHz but reaches less far; 2.4 GHz reaches further but is shared with many devices. Choosing one stops the adapter from hopping between them.",
            "Intel documents it for places with interference. It does not make a weak signal stronger, and a 5 GHz preference can leave you without signal far from the router. If you are unsure, leave it alone.",
            "Low to medium. Restore puts the previous value back.",
            "Runs Set-NetAdapterAdvancedProperty with the driver's own setting name and the value you choose."),
        [WifiRoamId] = (
            "Wi-Fi roaming aggressiveness",
            "How early the adapter looks for a stronger access point when the signal gets weaker. Higher values switch sooner; lower values stay connected longer.",
            "Only matters with several access points (mesh, repeaters) or when you move around. With one router it does nothing useful. Intel's default, Medium, is its recommended value.",
            "Low. Restore puts the previous value back.",
            "Runs Set-NetAdapterAdvancedProperty with the driver's own setting name and the value you choose."),
        [WifiBgScanId] = (
            "Wi-Fi background scanning",
            "The adapter periodically scans other channels for access points. Each scan briefly interrupts traffic, which shows up as a ping spike every minute or so. Blocking background scans avoids that.",
            "Intel says it helps programs that are sensitive to brief interruptions and advises against it if you move around during the day, because the adapter then finds new access points later. Only drivers that offer the setting show it.",
            "Low to medium. Restore puts the previous value back.",
            "Runs Set-NetAdapterAdvancedProperty with the driver's own setting name and the value you choose."),
        [FlushDnsId] = (
            "Clear DNS cache",
            "Clears this computer's list of remembered name lookups. Fixes sites that won't open because the cache still holds an old address.",
            "It does not speed anything up. The cache refills as you browse, so the first visit to each site may be a little slower. There is nothing to restore.",
            "None.",
            "Runs Clear-DnsClientCache."),
    };
}
