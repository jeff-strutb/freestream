using System.IO;
using System.Windows;
using System.Windows.Threading;
using GpuPvmManager.App.Services;
using GpuPvmManager.App.ViewModels;
using GpuPvmManager.App.Views;
using GpuPvmManager.Host;
using GpuPvmManager.Host.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Wpf.Ui;
using Wpf.Ui.Appearance;

namespace GpuPvmManager.App;

public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;

    /// <summary>Started by the resume task after a restart during a host driver update.</summary>
    public static bool ResumeDriverUpdate { get; private set; }

    /// <summary>Started with --demo: sample virtual machines, nothing read from or run on the host.</summary>
    public static bool IsDemo { get; private set; }

    public static new MainWindow MainWindow => (MainWindow)Current.MainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ResumeDriverUpdate = e.Args.Contains(GpuPvmManager.Host.Services.HostDriverUpdateService.ResumeArgument, StringComparer.OrdinalIgnoreCase);
        IsDemo = e.Args.Contains(DemoData.Argument, StringComparer.OrdinalIgnoreCase);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // A demo keeps its settings, journal and logs out of %ProgramData%.
        var paths = IsDemo ? new AppPaths(Path.Combine(Path.GetTempPath(), "GpuPvmManager-demo")) { Demo = true } : new AppPaths();
        paths.EnsureCreated();

        // Serilog rolling file in %ProgramData%\GpuPvmManager\logs, 14 days retained.
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(Path.Combine(paths.Logs, "app-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        var services = new ServiceCollection();
        services.AddLogging(b => b.AddSerilog(Log.Logger, dispose: true));
        services.AddGpuPvmHost(paths);
        services.AddSingleton<IContentDialogService, ContentDialogService>();
        services.AddSingleton<DialogService>();
        services.AddSingleton<PowerFlow>();
        services.AddSingleton<DriverSyncFlow>();
        if (IsDemo)
            services.AddSingleton(sp => new ShellState(sp.GetRequiredService<InventoryService>(), DemoData.Snapshot()));
        else
            services.AddSingleton<ShellState>();
        services.AddSingleton<WalkthroughLauncher>();

        services.AddTransient<VmListViewModel>();
        services.AddTransient<VmDetailsViewModel>();
        services.AddTransient<NewVmViewModel>();
        services.AddTransient<HostViewModel>();
        services.AddTransient<OsLibraryViewModel>();
        services.AddTransient<OsLibraryPage>();
        services.AddTransient<ActivityViewModel>();
        services.AddTransient<SettingsViewModel>();

        // NavigationView creates pages through the service provider.
        services.AddTransient<VirtualMachinesPage>();
        services.AddTransient<VmDetailsPage>();
        // Normally a fresh form; while a run is going, the page showing it.
        services.AddTransient(sp => sp.GetRequiredService<ShellState>().ActiveNewVmPage as NewVmPage
                                    ?? new NewVmPage(sp.GetRequiredService<NewVmViewModel>(), sp.GetRequiredService<ShellState>()));
        services.AddTransient<HostPage>();
        services.AddTransient<ActivityPage>();
        services.AddTransient<SettingsPage>();

        services.AddTransient<GpuPvmManager.App.ViewModels.Walkthroughs.DriverUpdateViewModel>();
        services.AddTransient<GpuPvmManager.App.ViewModels.Walkthroughs.DedicateGpuViewModel>();
        services.AddTransient<GpuPvmManager.App.ViewModels.Walkthroughs.LinuxSetupViewModel>();
        services.AddTransient<GpuPvmManager.App.ViewModels.Walkthroughs.FirstRunViewModel>();
        services.AddTransient<GpuPvmManager.App.Views.Walkthroughs.DriverUpdateWindow>();
        services.AddTransient<GpuPvmManager.App.Views.Walkthroughs.DedicateGpuWindow>();
        services.AddTransient<GpuPvmManager.App.Views.Walkthroughs.LinuxSetupWindow>();
        services.AddTransient<GpuPvmManager.App.Views.Walkthroughs.FirstRunWindow>();
        services.AddSingleton<MainWindow>();
        Services = services.BuildServiceProvider();

        Log.Information("GPU-P VM Manager {Version} starting", typeof(App).Assembly.GetName().Version);

        // Theme follows the system.
        ApplicationThemeManager.ApplySystemTheme();

        var window = Services.GetRequiredService<MainWindow>();
        Current.MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.CloseAndFlush();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Fatal(e.Exception, "Unhandled exception");
        Log.CloseAndFlush();
    }
}
