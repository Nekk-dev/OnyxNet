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
using OnyxNet.Network.Native;
using OnyxNet.Network.Platform;
using OnyxNet.Storage;
using OnyxNet.Storage.Repositories;
using Serilog;

namespace OnyxNet.App;

public partial class App : Application
{
    private IHost? _host;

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

        DispatcherUnhandledException += (_, args) =>
        {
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
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Startup failed");
            MessageBox.Show($"ONYXNET could not start.\n\n{ex.Message}\n\nLog folder: {AppPaths.LogDirectory}",
                "ONYXNET", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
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

        // UI services
        s.AddSingleton<IUiDispatcher, UiDispatcher>();
        s.AddSingleton<IDialogService, DialogService>();
        s.AddSingleton<INavigationService, NavigationService>();

        // Pages (singletons so filters, selection and history survive navigation)
        s.AddSingleton<DashboardViewModel>();
        s.AddSingleton<ConnectionsViewModel>();
        s.AddSingleton<SettingsViewModel>();
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<DashboardViewModel>());
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<ConnectionsViewModel>());
        s.AddSingleton<PageViewModelBase>(sp => sp.GetRequiredService<SettingsViewModel>());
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
