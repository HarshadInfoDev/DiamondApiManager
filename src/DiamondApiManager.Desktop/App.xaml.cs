using System.IO;
using System.Windows;
using System.Windows.Threading;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Desktop.Services;
using DiamondApiManager.Desktop.ViewModels;
using DiamondApiManager.Infrastructure;
using DiamondApiManager.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DiamondApiManager.Desktop;

public partial class App
{
    private ServiceProvider? _services;
    private ILogger<App>? _logger;

    public static IServiceProvider Services => ((App)Current)._services!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var options = StartupOptions.Parse(e.Args);
        IAppPaths paths;
        try
        {
            paths = new AppPaths(options.DataRoot);
            paths.EnsureCreated();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"The application data folder could not be created.\n\n{ex.Message}", "Diamond API Manager", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(2);
            return;
        }

        var sc = new ServiceCollection();
        sc.AddDiamondLogging(paths);
        try
        {
            sc.AddDiamondApiManager(paths);
            sc.AddDesktop();
            _services = sc.BuildServiceProvider();
            _ = _services.GetRequiredService<ISettingsStore>().Current; // reports a locked settings file instead of replacing it
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show($"The application data could not be opened.\n\n{ex.Message}", "Diamond API Manager", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(2);
            return;
        }
        _logger = _services.GetRequiredService<ILogger<App>>();
        _logger.LogInformation("Diamond API Manager {Version} starting. Data folder: {Data}", AppInfo.Version, paths.DataRoot);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            _logger?.LogCritical(args.ExceptionObject as Exception, "Unhandled exception");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _logger?.LogError(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };

        var settings = _services.GetRequiredService<ISettingsStore>();
        _services.GetRequiredService<ThemeService>().Apply(settings.Current.Theme);
        FirstRunInitialization(settings, paths);

        var main = new MainWindow { DataContext = _services.GetRequiredService<MainViewModel>() };
        MainWindow = main;
        main.Show();

        if (options.SmokeTestResultFile is not null)
            SmokeTest.Run(main, options.SmokeTestResultFile, _services);
    }

    private void FirstRunInitialization(ISettingsStore settings, IAppPaths paths)
    {
        var s = settings.Current;
        if (s.FirstRunCompleted) return;
        s.FirstRunCompleted = true;
        _ = settings.SaveAsync(s);
        _logger?.LogInformation("First run: data folders created at {Path}", paths.DataRoot);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.LogError(e.Exception, "Unhandled UI exception");
        MessageBox.Show(
            "Something went wrong, but your data is safe.\n\n" + e.Exception.Message +
            "\n\nDetails were written to the log file (Settings → Open logs folder).",
            "Diamond API Manager", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _logger?.LogInformation("Application closing.");
            _services?.Dispose(); // flushes logs, disposes HTTP handlers
        }
        catch (Exception)
        {
            // Never block shutdown.
        }
        base.OnExit(e);
    }
}

/// <summary>Command-line switches (used by automated tests; ordinary users need none).</summary>
public sealed record StartupOptions(string? DataRoot, string? SmokeTestResultFile)
{
    public static StartupOptions Parse(string[] args)
    {
        string? data = null, smoke = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--data", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) data = args[++i];
            else if (args[i].Equals("--smoke-test", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) smoke = Path.GetFullPath(args[++i]);
        }
        return new StartupOptions(data, smoke);
    }
}
