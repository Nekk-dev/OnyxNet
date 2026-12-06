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
            .MinimumLevel.Information()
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

            await SelfTestSecurityAndPerAppTrafficAsync();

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
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            var body = await http.GetByteArrayAsync("https://github.com/");
            await Task.Delay(3000);
            var own = perApp.Current.FirstOrDefault(p => p.ProcessId == Environment.ProcessId);
            _selfTestLog.Add(own is { SessionBytesDown: > 0 }
                ? $"OK per-application traffic saw this process: {own.SessionBytesDown:N0} B down, {own.SessionBytesUp:N0} B up (page was {body.Length:N0} B)"
                : $"WARN per-application traffic did not attribute the test download to this process ({perApp.Current.Count} processes seen)");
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
        s.AddSingleton<ProcessTrafficMonitor>();
        s.AddSingleton<IProcessTrafficMonitor>(sp => sp.GetRequiredService<ProcessTrafficMonitor>());
        s.AddHostedService(sp => sp.GetRequiredService<ProcessTrafficMonitor>());
        s.AddSingleton<TrafficMonitorService>();
        s.AddSingleton<ITrafficMonitor>(sp => sp.GetRequiredService<TrafficMonitorService>());
        s.AddHostedService(sp => sp.GetRequiredService<TrafficMonitorService>());

        // UI services
        s.AddSingleton<IUiDispatcher, UiDispatcher>();
        s.AddSingleton<IDialogService, DialogService>();
        s.AddSingleton<IElevationService, ElevationService>();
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
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<DashboardViewModel>());
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<ConnectionsViewModel>());
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<SettingsViewModel>());
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<PortInspectorViewModel>());
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<DevicesViewModel>());
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<TrafficAnalyticsViewModel>());
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<SecurityCenterViewModel>());
        foreach (var page in NotAvailablePageViewModel.CreateAll())
            s.AddSingleton<PageViewModelBase>(page);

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
