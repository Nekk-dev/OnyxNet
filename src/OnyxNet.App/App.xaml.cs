using System.IO;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OnyxNet.App.Navigation;
using OnyxNet.App.Services;
using OnyxNet.App.ViewModels;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;
using OnyxNet.Network.Optimizer;
using OnyxNet.P2P;
using OnyxNet.Network.Connections;
using OnyxNet.Network.Devices;
using OnyxNet.Network.Ports;
using OnyxNet.Network.Native;
using OnyxNet.Network.Platform;
using OnyxNet.Security;
using OnyxNet.Storage;
using OnyxNet.Traffic;
using OnyxNet.Storage.Repositories;
using Serilog;

namespace OnyxNet.App;

public partial class App : Application
{
    private IHost? _host;
    private bool _selfTest;
    private readonly List<string> _selfTestLog = [];
    private int _selfTestFailures;

    public static string AppVersion { get; } = ResolveVersion();

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppPaths.EnsureCreated();
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(LogControl.Level)
            .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
            .WriteTo.File(Path.Combine(AppPaths.LogDirectory, "onyxnet-.log"),
                rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {SourceContext} {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        _selfTest = e.Args.Contains("--self-test", StringComparer.OrdinalIgnoreCase);

        DispatcherUnhandledException += (_, args) =>
        {
            if (_selfTest)
            {
                // Automated check: never show a dialog, record the failure instead.
                Log.Error(args.Exception, "Unhandled UI exception during self-test");
                _selfTestLog.Add("FAIL unhandled exception: " + args.Exception);
                _selfTestFailures++;
                args.Handled = true;
                return;
            }

            // A bug in one view must not take the whole monitor down: log it, tell the user, keep running.
            Log.Error(args.Exception, "Unhandled UI exception");
            args.Handled = true;
            MessageBox.Show($"Something went wrong, but ONYXNET is still running.\n\n{args.Exception.Message}\n\nDetails were written to the log folder.",
                "ONYXNET", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };

        try
        {
            _host = BuildHost();

            var db = _host.Services.GetRequiredService<Database>();
            db.Initialize();

            // Apply saved settings (refresh interval) before monitoring starts.
            await _host.Services.GetRequiredService<SettingsViewModel>().LoadAsync();

            await _host.StartAsync();

            var window = _host.Services.GetRequiredService<MainWindow>();
            MainWindow = window;
            _host.Services.GetRequiredService<IAppearanceService>().Attach(window);
            window.Show();
            Log.Information("ONYXNET {Version} started ({Privilege})", AppVersion, _host.Services.GetRequiredService<IAppStatusService>().Privilege);

            if (_selfTest) await RunSelfTestAsync(window);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Startup failed");
            MessageBox.Show($"ONYXNET could not start.\n\n{ex.Message}\n\nLog folder: {AppPaths.LogDirectory}",
                "ONYXNET", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>
    /// `OnyxNet.exe --self-test`: opens every page, waits for live data, saves a screenshot of each page and exits with
    /// code 0 only if nothing failed. Used by CI so XAML and wiring errors that only appear at run time are caught.
    /// </summary>
    private async Task RunSelfTestAsync(Window window)
    {
        var dir = Path.Combine(AppPaths.DataDirectory, "selftest");
        Directory.CreateDirectory(dir);
        try
        {
            var nav = _host!.Services.GetRequiredService<INavigationService>();
            var monitor = _host.Services.GetRequiredService<IConnectionMonitor>();

            // Give the engines time to deliver a first reading.
            for (var i = 0; i < 40 && monitor.Latest is null; i++) await Task.Delay(250);
            _selfTestLog.Add(monitor.Latest is null ? "FAIL no connection snapshot received" : $"OK connection snapshot: {monitor.Latest.Entries.Count} entries");
            if (monitor.Latest is null) _selfTestFailures++;

            var traffic = _host.Services.GetRequiredService<ITrafficMonitor>();
            for (var i = 0; i < 40 && traffic.Latest is null; i++) await Task.Delay(250);
            // No active adapter (some CI images) is a warning, not a failure.
            _selfTestLog.Add(traffic.Latest is { Available: true } t
                ? $"OK traffic snapshot: {t.Adapters.Count} adapter(s)"
                : "WARN no traffic snapshot (no active adapter or counters unreadable)");

            await SelfTestSettingsAsync(window);
            await SelfTestSecurityAndPerAppTrafficAsync();
            await SelfTestOptimizerAsync();

            foreach (var page in Enum.GetValues<PageId>())
            {
                nav.NavigateTo(page);
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                await Task.Delay(1200); // lets the fade-in finish and live data bind
                window.UpdateLayout();

                var main = (MainViewModel)window.DataContext;
                var ok = main.CurrentPage?.Id == page && FindVisual<System.Windows.Controls.UserControl>(window) is not null;
                _selfTestLog.Add($"{(ok ? "OK" : "FAIL")} page {page} -> {main.CurrentPage?.GetType().Name}");
                if (!ok) _selfTestFailures++;

                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                    Math.Max(1, (int)window.ActualWidth), Math.Max(1, (int)window.ActualHeight), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                rtb.Render(window);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                await using var fs = File.Create(Path.Combine(dir, $"{(int)page + 1:00}-{page}.png"));
                enc.Save(fs);
            }
        }
        catch (Exception ex)
        {
            _selfTestLog.Add("FAIL " + ex);
            _selfTestFailures++;
        }

        _selfTestLog.Add(_selfTestFailures == 0 ? "SELF-TEST PASSED" : $"SELF-TEST FAILED ({_selfTestFailures})");
        File.WriteAllLines(Path.Combine(dir, "selftest.log"), _selfTestLog);
        Shutdown(_selfTestFailures == 0 ? 0 : 1);
    }

    /// <summary>Exercises the settings that change the system or the window: start with Windows, interface size, alert sensitivity and database compaction.</summary>
    private async Task SelfTestSettingsAsync(Window window)
    {
        var startup = _host!.Services.GetRequiredService<IStartupRegistration>();
        var before = startup.IsEnabled();
        var error = startup.SetEnabled(true);
        var on = startup.IsEnabled();
        startup.SetEnabled(false);
        var off = !startup.IsEnabled();
        if (before) startup.SetEnabled(true);
        var startupOk = error is null && on && off;
        _selfTestLog.Add(startupOk ? "OK start with Windows: turned on, read back, turned off" : $"FAIL start with Windows (error {error}, on {on}, off {off})");
        if (!startupOk) _selfTestFailures++;

        var appearance = _host.Services.GetRequiredService<IAppearanceService>();
        appearance.SetScale(125);
        window.UpdateLayout();
        var scaled = window.Content is System.Windows.FrameworkElement { LayoutTransform: System.Windows.Media.ScaleTransform { ScaleX: 1.25 } };
        appearance.SetScale(100);
        _selfTestLog.Add(scaled ? "OK interface size: 125% applied to the window and reset" : "FAIL interface size did not change the window");
        if (!scaled) _selfTestFailures++;

        var security = _host.Services.GetRequiredService<ISecurityMonitor>();
        await security.SetMinimumRiskAsync(OnyxNet.Core.Models.RiskLevel.High);
        var highOnly = security.Alerts.Where(a => a.IsActive).All(a => a.Finding.Risk == OnyxNet.Core.Models.RiskLevel.High);
        await security.SetMinimumRiskAsync(OnyxNet.Core.Models.RiskLevel.Low);
        _selfTestLog.Add(highOnly ? "OK alert sensitivity: only high-risk alerts stay active at 'High only'" : "FAIL alert sensitivity left lower-risk alerts active");
        if (!highOnly) _selfTestFailures++;

        try
        {
            var (a, b) = await _host.Services.GetRequiredService<IDatabaseMaintenance>().CompactAsync();
            _selfTestLog.Add($"OK database compacted: {a:N0} B -> {b:N0} B");
        }
        catch (Exception ex)
        {
            _selfTestLog.Add("FAIL database compaction: " + ex.Message);
            _selfTestFailures++;
        }
    }

    /// <summary>
    /// Network Optimizer on a real Windows machine: reads every tweak, runs the connection test, and (elevated, as on CI runners)
    /// applies and restores each tweak, checking that the original state comes back.
    /// </summary>
    private async Task SelfTestOptimizerAsync()
    {
        var sp = _host!.Services;
        var tweaks = sp.GetRequiredService<INetworkTweaks>();
        var runner = sp.GetRequiredService<ISystemCommandRunner>();
        var adapters = sp.GetRequiredService<IAdapterProvider>();
        try
        {
            foreach (var t in await tweaks.ReadAsync())
            {
                var unknown = t.Status == OnyxNet.Core.Models.TweakStatus.Unknown;
                _selfTestLog.Add($"{(unknown ? "WARN" : "OK")} optimizer reads {t.Id}: {t.Status} - {t.Current}{(t.Detail is null ? "" : " (" + t.Detail + ")")}");
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var report = await sp.GetRequiredService<INetworkDiagnostics>().RunAsync(null, cts.Token);
            foreach (var l in report.Latency)
                _selfTestLog.Add($"OK optimizer ping {l.Target.Label}: {l.Received}/{l.Sent} replies, avg {(l.AvgMs.HasValue ? l.AvgMs.Value.ToString("0.0") + " ms" : "none")}, loss {l.LossPercent:0}%");
            foreach (var d in report.Dns)
                _selfTestLog.Add($"OK optimizer dns {d.Label}: {d.Answered}/{d.Attempts} answered, median {(d.MedianMs.HasValue ? d.MedianMs.Value.ToString("0.0") + " ms" : "none")}");
            _selfTestLog.Add($"OK optimizer findings: {report.Findings.Count}");
            if (report.Latency.Count == 0) { _selfTestLog.Add("WARN optimizer test had no targets (no active adapter)"); }
        }
        catch (Exception ex)
        {
            _selfTestLog.Add("FAIL optimizer read/test: " + ex.Message);
            _selfTestFailures++;
            return;
        }

        if (!tweaks.CanChangeSystem) { _selfTestLog.Add("SKIP optimizer apply/restore needs administrator"); return; }

        async Task RoundTripAsync(string id, string? option, Func<Task<string>>? snapshot = null)
        {
            try
            {
                var before = (await tweaks.ReadAsync()).Single(t => t.Id == id);
                var testable = before.Status == OnyxNet.Core.Models.TweakStatus.Available || (id == "dns" && before.Status == OnyxNet.Core.Models.TweakStatus.AlreadyOptimal);
                if (!testable)
                {
                    _selfTestLog.Add($"SKIP optimizer {id} round trip: {before.Status}");
                    return;
                }
                var snap0 = snapshot is null ? "" : await snapshot();
                var applied = await tweaks.ApplyAsync(id, option);
                var mid = (await tweaks.ReadAsync()).Single(t => t.Id == id);
                var reverted = await tweaks.RevertAsync(id);
                var after = (await tweaks.ReadAsync()).Single(t => t.Id == id);
                var snap1 = snapshot is null ? "" : await snapshot();
                var ok = applied.Success && mid.Status == OnyxNet.Core.Models.TweakStatus.Applied && reverted.Success && after.Status == before.Status && snap0 == snap1;
                _selfTestLog.Add($"{(ok ? "OK" : "FAIL")} optimizer {id}: apply={applied.Success} status={mid.Status} restore={reverted.Success} after={after.Status} (before {before.Status}){(snapshot is null ? "" : $" state '{snap0}' -> '{snap1}'")}");
                if (!ok)
                {
                    _selfTestLog.Add($"  apply: {applied.Message} | restore: {reverted.Message}");
                    _selfTestFailures++;
                }
            }
            catch (Exception ex)
            {
                _selfTestLog.Add($"FAIL optimizer {id} round trip: {ex.Message}");
                _selfTestFailures++;
            }
        }

        string DnsState() => string.Join(",", adapters.GetAdapters().Where(a => a.IsUp && a.Gateways.Count > 0).SelectMany(a => a.DnsServers.Select(d => a.Id + ":" + d)).OrderBy(x => x));

        await RoundTripAsync("nagle", null);
        await RoundTripAsync("nicpower", null);
        // Adapter driver settings are changed with -NoRestart, so the runner's connection is not interrupted.
        foreach (var id in new[] { "ifmod", "eee", "rxbuf" }) await RoundTripAsync(id, null);

        // RSS is normally already on, so turn it off first (no adapter restart) to give the tweak something to repair, then leave it as found.
        // This exercises the real Set-NetAdapterAdvancedProperty write and restore path.
        if (tweaks.ActiveAdapterName is { } nic)
        {
            var env = new Dictionary<string, string> { ["ONYX_ADAPTER"] = nic };
            const string read = "(Get-NetAdapterAdvancedProperty -Name $env:ONYX_ADAPTER -RegistryKeyword '*RSS' -ErrorAction Stop).RegistryValue";
            var cur = await runner.RunPowerShellAsync(read, env, CancellationToken.None);
            if (cur.Ok && cur.Output.Trim() == "1")
            {
                try
                {
                    var off = await runner.RunPowerShellAsync("Set-NetAdapterAdvancedProperty -Name $env:ONYX_ADAPTER -RegistryKeyword '*RSS' -RegistryValue 0 -NoRestart", env, CancellationToken.None);
                    if (!off.Ok) _selfTestLog.Add("WARN could not prepare the RSS test: " + off.Error);
                    else await RoundTripAsync("rss", null);
                }
                finally
                {
                    await runner.RunPowerShellAsync("Set-NetAdapterAdvancedProperty -Name $env:ONYX_ADAPTER -RegistryKeyword '*RSS' -RegistryValue 1 -NoRestart", env, CancellationToken.None);
                    var now = (await runner.RunPowerShellAsync(read, env, CancellationToken.None)).Output.Trim();
                    _selfTestLog.Add(now == "1" ? "OK optimizer RSS left as found (on)" : $"FAIL optimizer RSS not back on (value '{now}')");
                    if (now != "1") _selfTestFailures++;
                }
            }
            else _selfTestLog.Add($"SKIP optimizer RSS write test: value is '{cur.Output.Trim()}' ({cur.Error})");
        }
        await RoundTripAsync("dns", "cloudflare", () => Task.FromResult(DnsState()));

        // TCP auto-tuning: put it into a restricted state through PowerShell first so the tweak has something to repair, then leave it as found.
        var levelResult = await runner.RunPowerShellAsync("(Get-NetTCPSetting -SettingName Internet).AutoTuningLevelLocal", null, CancellationToken.None);
        var original = levelResult.Output.Trim();
        if (levelResult.Ok && original.Equals("Normal", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var restrict = await runner.RunPowerShellAsync("Set-NetTCPSetting -SettingName Internet -AutoTuningLevelLocal Restricted", null, CancellationToken.None);
                if (!restrict.Ok) { _selfTestLog.Add("WARN could not prepare the TCP auto-tuning test: " + restrict.Error); }
                else await RoundTripAsync("tcpautotune", null);
            }
            finally
            {
                var back = await runner.RunPowerShellAsync("Set-NetTCPSetting -SettingName Internet -AutoTuningLevelLocal Normal", null, CancellationToken.None);
                var now = (await runner.RunPowerShellAsync("(Get-NetTCPSetting -SettingName Internet).AutoTuningLevelLocal", null, CancellationToken.None)).Output.Trim();
                _selfTestLog.Add(back.Ok && now.Equals("Normal", StringComparison.OrdinalIgnoreCase) ? "OK optimizer TCP auto-tuning left as found (Normal)" : $"FAIL optimizer TCP auto-tuning not back to Normal (is '{now}')");
                if (!(back.Ok && now.Equals("Normal", StringComparison.OrdinalIgnoreCase))) _selfTestFailures++;
            }
        }
        else _selfTestLog.Add($"SKIP optimizer TCP auto-tuning round trip: level is '{original}'");

        await SelfTestBackupAndLoadAsync(tweaks, adapters);

        var flush = await tweaks.ApplyAsync("flushdns", null);
        _selfTestLog.Add($"{(flush.Success ? "OK" : "FAIL")} optimizer flush DNS cache: {flush.Message}");
        if (!flush.Success) _selfTestFailures++;
    }

    /// <summary>Snapshot, export/import and restore with real Windows; restore point; the load test against the real server.</summary>
    private async Task SelfTestBackupAndLoadAsync(INetworkTweaks tweaks, IAdapterProvider adapters)
    {
        string Dns() => string.Join(",", adapters.GetAdapters().Where(a => a.IsUp && a.Gateways.Count > 0).SelectMany(a => a.DnsServers).OrderBy(x => x));
        try
        {
            var before = Dns();
            var snap = await tweaks.CreateSnapshotAsync("Self-test snapshot");
            var file = OnyxNet.Core.Common.SnapshotFile.Serialize(snap);
            var parsed = OnyxNet.Core.Common.SnapshotFile.TryParse(file, out var parseError);
            var restored = parsed is null ? new OnyxNet.Core.Models.TweakResult(false, "import failed: " + parseError) : await tweaks.RestoreSnapshotAsync(parsed);
            var ok = parsed is not null && restored.Success && Dns() == before;
            _selfTestLog.Add($"{(ok ? "OK" : "FAIL")} optimizer snapshot: {snap.Tweaks.Count} setting(s) ({string.Join(",", snap.Tweaks.Keys)}), exported {file.Length:N0} chars, imported, restored={restored.Success}, DNS unchanged={Dns() == before}");
            if (!ok) { _selfTestLog.Add("  " + restored.Message); _selfTestFailures++; }
        }
        catch (Exception ex)
        {
            _selfTestLog.Add("FAIL optimizer snapshot: " + ex.Message);
            _selfTestFailures++;
        }

        var rp = await tweaks.CreateRestorePointAsync();
        _selfTestLog.Add($"{(rp.Success ? "OK" : "WARN")} optimizer restore point: {rp.Message}");

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var load = _host!.Services.GetRequiredService<INetworkLoadTest>();
            var r = await load.RunBufferbloatAsync(null, cts.Token);
            foreach (var p in new[] { r.Idle, r.Download, r.Upload })
                _selfTestLog.Add($"INFO optimizer load {p.Name}: {p.Received}/{p.Sent} replies, avg {(p.AvgMs.HasValue ? p.AvgMs.Value.ToString("0.0") + " ms" : "none")}, speed {(p.ThroughputMbps.HasValue ? p.ThroughputMbps.Value.ToString("0.0") + " Mbit/s" : "none")}{(p.Error is null ? "" : ", error " + p.Error)}");
            var moved = r.Download.ThroughputMbps is > 0 && r.Upload.ThroughputMbps is > 0;
            _selfTestLog.Add($"{(moved ? "OK" : "WARN")} optimizer load test: grade {r.Grade}; download {r.Download.ThroughputMbps:0.0} Mbit/s, upload {r.Upload.ThroughputMbps:0.0} Mbit/s");
            var mtu = await load.RunMtuAsync(cts.Token);
            _selfTestLog.Add($"INFO optimizer path MTU: {(mtu.PathMtu is { } m ? m + " bytes" : mtu.Error)}");
        }
        catch (Exception ex)
        {
            _selfTestLog.Add("FAIL optimizer load test: " + ex.Message);
            _selfTestFailures++;
        }
    }

    /// <summary>Checks that the security engine ran and, when elevated (as on CI runners), that per-application traffic really sees this process' own download.</summary>
    private async Task SelfTestSecurityAndPerAppTrafficAsync()
    {
        var security = _host!.Services.GetRequiredService<ISecurityMonitor>();
        for (var i = 0; i < 40 && security.LastEvaluated is null; i++) await Task.Delay(250);
        _selfTestLog.Add(security.LastEvaluated is null
            ? "WARN security engine has not evaluated yet"
            : $"OK security engine evaluated: {security.Alerts.Count} alert(s), firewall {(security.Firewall is { Available: true } fw ? string.Join("/", fw.Profiles.Select(p => p.Profile + "=" + (p.Enabled ? "on" : "off"))) : "unreadable: " + security.Firewall?.Error)}");

        var status = _host.Services.GetRequiredService<IAppStatusService>();
        var perApp = _host.Services.GetRequiredService<IProcessTrafficMonitor>();
        if (status.Privilege != OnyxNet.Core.Models.PrivilegeLevel.Administrator)
        {
            _selfTestLog.Add($"SKIP per-application traffic needs administrator (state {perApp.State})");
            return;
        }

        for (var i = 0; i < 40 && perApp.State is OnyxNet.Core.Models.ProcessTrafficState.Starting or OnyxNet.Core.Models.ProcessTrafficState.Stopped; i++) await Task.Delay(250);
        if (perApp.State != OnyxNet.Core.Models.ProcessTrafficState.Running)
        {
            _selfTestLog.Add($"WARN per-application traffic not running: {perApp.State} {perApp.Detail}");
            return;
        }

        try
        {
            // The P2P Tracker follows this very process, so its endpoints can be checked against known traffic.
            var tracker = _host.Services.GetRequiredService<IP2PTracker>();
            var self = Process.GetCurrentProcess().ProcessName;
            tracker.Start(new OnyxNet.Core.Models.P2PTarget(self, Environment.ProcessPath));

            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            var body = await http.GetByteArrayAsync("https://github.com/");

            // One small UDP datagram (a DNS query) to a public resolver: UDP peers are only visible through the network trace.
            try
            {
                using var udp = new System.Net.Sockets.UdpClient();
                var query = new byte[] { 0x12, 0x34, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0, 6, (byte)'g', (byte)'i', (byte)'t', (byte)'h', (byte)'u', (byte)'b', 3, (byte)'c', (byte)'o', (byte)'m', 0, 0, 1, 0, 1 };
                await udp.SendAsync(query, query.Length, "1.1.1.1", 53);
            }
            catch (Exception ex) { _selfTestLog.Add("WARN could not send the UDP test datagram: " + ex.Message); }

            await Task.Delay(3000);
            var own = perApp.Current.FirstOrDefault(p => p.ProcessId == Environment.ProcessId);
            _selfTestLog.Add(own is { SessionBytesDown: > 0 }
                ? $"OK per-application traffic saw this process: {own.SessionBytesDown:N0} B down, {own.SessionBytesUp:N0} B up (page was {body.Length:N0} B)"
                : $"WARN per-application traffic did not attribute the test download to this process ({perApp.Current.Count} processes seen)");

            await Task.Delay(1500); // let the tracker tick once more
            var eps = tracker.Endpoints;
            var tcp = eps.FirstOrDefault(e => e.Protocol == OnyxNet.Core.Models.TransportProtocol.Tcp && e.RemotePort == 443 && !e.IsLocalNetwork);
            _selfTestLog.Add(tcp is not null && tcp.BytesDown == 0
                ? $"FAIL P2P Tracker saw the HTTPS peer {tcp.RemoteAddress}:{tcp.RemotePort} but no bytes came back from it (remote address of receive events is probably wrong)"
                : tcp is not null
                ? $"OK P2P Tracker saw the HTTPS peer {tcp.RemoteAddress}:{tcp.RemotePort} (seen by {tcp.Source}, {tcp.BytesDown:N0} B down) classified {OnyxNet.P2P.EndpointClassifier.ClassText(tcp.Classification.Class)}"
                : $"WARN P2P Tracker did not see a TCP endpoint on port 443 ({eps.Count} endpoint(s))");
            var udpEp = eps.FirstOrDefault(e => e.Protocol == OnyxNet.Core.Models.TransportProtocol.Udp && e.RemotePort == 53);
            _selfTestLog.Add(udpEp is not null
                ? $"OK P2P Tracker saw the UDP peer {udpEp.RemoteAddress}:{udpEp.RemotePort} ({udpEp.BytesUp:N0} B up) through the network trace"
                : $"WARN P2P Tracker did not see the UDP test peer ({eps.Count} endpoint(s): {string.Join(", ", eps.Take(8).Select(e => e.Protocol + " " + e.RemoteAddress + ":" + e.RemotePort))})");

            var summary = _host.Services.GetRequiredService<IFlowSummary>().Snapshot(5);
            var tcpTotal = summary.Protocols.First(p => p.Protocol == OnyxNet.Core.Models.TransportProtocol.Tcp);
            var udpTotal = summary.Protocols.First(p => p.Protocol == OnyxNet.Core.Models.TransportProtocol.Udp);
            _selfTestLog.Add(tcpTotal.BytesDown > 0
                ? $"OK traffic by protocol: TCP {tcpTotal.BytesDown:N0} B down / {tcpTotal.BytesUp:N0} B up, UDP {udpTotal.BytesDown:N0} B down / {udpTotal.BytesUp:N0} B up, {summary.EndpointCount} remote address(es), top {summary.TopEndpoints.FirstOrDefault()?.Address}"
                : "WARN traffic by protocol saw no TCP bytes");

            var topAddress = summary.TopEndpoints.FirstOrDefault()?.Address;
            var topLocal = topAddress is not null && System.Net.IPAddress.TryParse(topAddress, out var topIp) && OnyxNet.Core.Common.IpClassifier.IsLocalOrPrivate(topIp);
            _selfTestLog.Add(topLocal ? $"WARN top remote address {topAddress} is on a private network (may be a proxy on this runner)" : "OK top remote address is a public host");

            var saved = await tracker.StopAsync();
            var history = await _host.Services.GetRequiredService<IGameSessionRepository>().LoadAsync(5);
            _selfTestLog.Add(saved is not null && history.Any(h => h.Id == saved.Id)
                ? $"OK P2P session saved: {saved.EndpointCount} endpoint(s), TCP {saved.TcpEndpoints} / UDP {saved.UdpEndpoints}"
                : "FAIL P2P session was not saved");
            if (saved is null || !history.Any(h => h.Id == saved.Id)) _selfTestFailures++;
        }
        catch (Exception ex)
        {
            _selfTestLog.Add("WARN could not run the per-application traffic check: " + ex.Message);
        }
    }

    private static T? FindVisual<T>(System.Windows.DependencyObject root) where T : System.Windows.DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T t) return t;
            if (FindVisual<T>(child) is { } found) return found;
        }
        return default;
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_host is not null)
            {
                await _host.StopAsync(TimeSpan.FromSeconds(3));
                _host.Dispose();
            }
        }
        catch (Exception ex) { Log.Error(ex, "Shutdown error"); }
        finally { await Log.CloseAndFlushAsync(); }
        base.OnExit(e);
    }

    private static IHost BuildHost()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Debug); // Serilog's level switch decides what is actually written
        builder.Logging.AddSerilog(Log.Logger, dispose: false);

        var s = builder.Services;

        // Core services
        s.AddSingleton<IAppStatusService>(_ => new AppStatusService(PrivilegeDetector.Detect(), AppVersion));
        s.AddSingleton(sp => new Database(AppPaths.DatabasePath, sp.GetRequiredService<ILogger<Database>>()));
        s.AddSingleton<ISettingsStore, SettingsStore>();
        s.AddSingleton<ITrustedItemStore, TrustedItemStore>();

        // Network engine: one background loop for the whole application.
        s.AddSingleton<IConnectionTableReader, IpHelperConnectionTableReader>();
        s.AddSingleton<IProcessInfoProvider, ProcessInfoProvider>();
        s.AddSingleton<ConnectionMonitorService>();
        s.AddSingleton<IConnectionMonitor>(sp => sp.GetRequiredService<ConnectionMonitorService>());
        s.AddHostedService(sp => sp.GetRequiredService<ConnectionMonitorService>());

        // Devices and ports
        s.AddSingleton<INeighborTableReader, NeighborTableReader>();
        s.AddSingleton<IAdapterProvider, AdapterProvider>();
        s.AddSingleton<IVendorLookup>(sp => new VendorLookup(AppPaths.DataDirectory, sp.GetRequiredService<ILogger<VendorLookup>>()));
        s.AddSingleton<IDeviceRepository, DeviceRepository>();
        s.AddSingleton<DeviceMonitorService>();
        s.AddSingleton<IDeviceMonitor>(sp => sp.GetRequiredService<DeviceMonitorService>());
        s.AddHostedService(sp => sp.GetRequiredService<DeviceMonitorService>());
        s.AddSingleton<IPortScanner, PortScanner>();
        s.AddSingleton<IFirewallInspector, FirewallInspector>();
        s.AddSingleton<IPublicIpLookup, PublicIpLookup>();

        // Security engine (observes only)
        s.AddSingleton<ISecurityAlertRepository, SecurityAlertRepository>();
        s.AddSingleton<SecurityMonitorService>();
        s.AddSingleton<ISecurityMonitor>(sp => sp.GetRequiredService<SecurityMonitorService>());
        s.AddHostedService(sp => sp.GetRequiredService<SecurityMonitorService>());

        // Traffic engine
        s.AddSingleton<IInterfaceCounterReader, InterfaceCounterReader>();
        s.AddSingleton<ITrafficRepository, TrafficRepository>();
        s.AddSingleton<Func<INetworkByteSource>>(_ => () => new EtwNetworkSource());
        s.AddSingleton<IFlowSummary, FlowSummaryService>();
        s.AddSingleton<ProcessTrafficMonitor>();
        s.AddSingleton<IProcessTrafficMonitor>(sp => sp.GetRequiredService<ProcessTrafficMonitor>());
        s.AddHostedService(sp => sp.GetRequiredService<ProcessTrafficMonitor>());
        s.AddSingleton<IGameSessionRepository, GameSessionRepository>();
        s.AddSingleton<IRunningProcessLister, RunningProcessLister>();
        s.AddSingleton<IPrivacySettings, PrivacySettings>();
        s.AddSingleton<P2PTrackerService>();
        s.AddSingleton<IP2PTracker>(sp => sp.GetRequiredService<P2PTrackerService>());
        s.AddSingleton<TrafficMonitorService>();
        s.AddSingleton<ITrafficMonitor>(sp => sp.GetRequiredService<TrafficMonitorService>());
        s.AddHostedService(sp => sp.GetRequiredService<TrafficMonitorService>());
        s.AddHostedService(sp => sp.GetRequiredService<P2PTrackerService>());

        // Network optimizer: measuring is separate from changing; changes need administrator rights and keep a backup of the original value.
        s.AddSingleton<INetworkDiagnostics, NetworkDiagnostics>();
        s.AddSingleton<INetworkLoadTest, NetworkLoadTest>();
        s.AddSingleton<ISystemCommandRunner, WindowsPowerShellRunner>();
        s.AddSingleton<IMachineRegistry, WindowsMachineRegistry>();
        s.AddSingleton<INetworkTweaks>(sp => new NetworkTweakService(
            sp.GetRequiredService<IAdapterProvider>(), sp.GetRequiredService<ISystemCommandRunner>(), sp.GetRequiredService<IMachineRegistry>(),
            sp.GetRequiredService<ISettingsStore>(), () => PrivilegeDetector.Detect() == PrivilegeLevel.Administrator,
            sp.GetRequiredService<ILogger<NetworkTweakService>>()));

        // UI services
        s.AddSingleton<IUiDispatcher, UiDispatcher>();
        s.AddSingleton<IDialogService, DialogService>();
        s.AddSingleton<IElevationService, ElevationService>();
        s.AddSingleton<IStartupRegistration, StartupRegistration>();
        s.AddSingleton<IAppearanceService, AppearanceService>();
        s.AddSingleton<IDatabaseMaintenance, DatabaseMaintenance>();
        s.AddSingleton<INavigationService, NavigationService>();

        // Pages (singletons so filters, selection and history survive navigation)
        s.AddSingleton<DashboardViewModel>();
        s.AddSingleton<ConnectionsViewModel>();
        s.AddSingleton<SettingsViewModel>();
        s.AddSingleton<LocalPortsViewModel>();
        s.AddSingleton<ScannerViewModel>();
        s.AddSingleton<ExposureViewModel>();
        s.AddSingleton<PortInspectorViewModel>();
        s.AddSingleton<DevicesViewModel>();
        s.AddSingleton<TrafficAnalyticsViewModel>();
        s.AddSingleton<SecurityCenterViewModel>();
        s.AddSingleton<P2PTrackerViewModel>();
        s.AddSingleton<NetworkMapViewModel>();
        s.AddSingleton<NetworkOptimizerViewModel>();
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<DashboardViewModel>());
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<ConnectionsViewModel>());
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<SettingsViewModel>());
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<PortInspectorViewModel>());
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<DevicesViewModel>());
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<TrafficAnalyticsViewModel>());
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<SecurityCenterViewModel>());
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<P2PTrackerViewModel>());
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<NetworkMapViewModel>());
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<NetworkOptimizerViewModel>());

        s.AddSingleton<StatusBarViewModel>();
        s.AddSingleton(sp => new MainViewModel(
            sp.GetRequiredService<INavigationService>(),
            sp.GetServices<PageViewModelBase>(),
            sp.GetRequiredService<StatusBarViewModel>(),
            AppVersion));
        s.AddSingleton<MainWindow>();

        return builder.Build();
    }

    private static string ResolveVersion()
    {
        var v = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(v)) return "1.0.0";
        var plus = v.IndexOf('+');
        return plus > 0 ? v[..plus] : v;
    }
}
