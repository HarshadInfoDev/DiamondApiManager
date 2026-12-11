using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Desktop.ViewModels;
using DiamondApiManager.Domain.Diamonds;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;

namespace DiamondApiManager.Desktop.Services;

public static class DesktopRegistration
{
    public static IServiceCollection AddDesktop(this IServiceCollection services)
    {
        services.AddSingleton<ThemeService>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<AppState>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<CompaniesViewModel>();
        services.AddSingleton<ApiConfigViewModel>();
        services.AddSingleton<MappingViewModel>();
        services.AddSingleton<DownloadViewModel>();
        services.AddSingleton<UploadViewModel>();
        services.AddSingleton<HistoryViewModel>();
        services.AddSingleton<ReportsViewModel>();
        services.AddSingleton<BackupViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<AboutViewModel>();
        return services;
    }
}

public static class AppInfo
{
    public static string Version =>
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "1.0.0";

    public static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    public static void OpenFile(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
}

/// <summary>State shared between pages (e.g. downloaded diamonds handed to the upload page).</summary>
public sealed class AppState
{
    public List<Diamond> DownloadedDiamonds { get; set; } = [];
    public string? DownloadedFrom { get; set; }
    public event EventHandler? CompaniesChanged;
    public void NotifyCompaniesChanged() => CompaniesChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class ThemeService(ISettingsStore settings)
{
    public string Current { get; private set; } = "Light";

    public void Apply(string? theme)
    {
        var name = string.Equals(theme, "Dark", StringComparison.OrdinalIgnoreCase) ? "Dark" : "Light";
        var dict = new ResourceDictionary { Source = new Uri($"pack://application:,,,/DiamondApiManager;component/Themes/{name}.xaml", UriKind.Absolute) };
        var merged = System.Windows.Application.Current.Resources.MergedDictionaries;
        if (merged.Count > 0) merged[0] = dict; else merged.Insert(0, dict);
        Current = name;
    }

    public async Task SetAsync(string theme)
    {
        Apply(theme);
        var s = settings.Current;
        s.Theme = Current;
        await settings.SaveAsync(s);
    }
}

public interface IDialogService
{
    bool Confirm(string title, string message, bool dangerous = false);
    void Info(string title, string message);
    void Error(string title, string message);
    string? OpenFile(string title, string filter, string? initialFolder = null);
    string? SaveFile(string title, string filter, string defaultName, string? initialFolder = null);
    /// <summary>Asks for a password. Returns null if cancelled, "" if the user chose to continue without one.</summary>
    string? PromptPassword(string title, string message, bool confirm, bool allowEmpty);
}

public sealed class DialogService : IDialogService
{
    public const string ExcelFilter = "Excel workbook (*.xlsx)|*.xlsx|CSV file (*.csv)|*.csv";
    public const string ImportFilter = "Excel or CSV (*.xlsx;*.csv)|*.xlsx;*.csv|Excel workbook (*.xlsx)|*.xlsx|CSV file (*.csv)|*.csv";

    /// <summary>When set (automated UI tests), file dialogs return these paths instead of opening.</summary>
    public static string? AutomationOpenPath => Environment.GetEnvironmentVariable("DIAMONDAPIMANAGER_TEST_OPEN_FILE");
    public static string? AutomationSaveFolder => Environment.GetEnvironmentVariable("DIAMONDAPIMANAGER_TEST_SAVE_FOLDER");
    public static bool AutoConfirm => Environment.GetEnvironmentVariable("DIAMONDAPIMANAGER_TEST_AUTOCONFIRM") == "1";

    private static Window? Owner => System.Windows.Application.Current?.MainWindow is { IsLoaded: true } w ? w : null;

    private static MessageBoxResult Show(string message, string title, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult) =>
        Owner is { } owner
            ? MessageBox.Show(owner, message, title, buttons, image, defaultResult)
            : MessageBox.Show(message, title, buttons, image, defaultResult);

    public bool Confirm(string title, string message, bool dangerous = false)
    {
        if (AutoConfirm) return true;
        return Show(message, title, MessageBoxButton.YesNo, dangerous ? MessageBoxImage.Warning : MessageBoxImage.Question,
            dangerous ? MessageBoxResult.No : MessageBoxResult.Yes) == MessageBoxResult.Yes;
    }

    public void Info(string title, string message)
    {
        if (AutoConfirm) return;
        Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information, MessageBoxResult.OK);
    }

    public void Error(string title, string message)
    {
        if (AutoConfirm) return;
        Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error, MessageBoxResult.OK);
    }

    public string? OpenFile(string title, string filter, string? initialFolder = null)
    {
        if (AutomationOpenPath is { Length: > 0 } p) return p;
        var dlg = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true };
        if (initialFolder is not null && Directory.Exists(initialFolder)) dlg.InitialDirectory = initialFolder;
        return (Owner is { } o ? dlg.ShowDialog(o) : dlg.ShowDialog()) == true ? dlg.FileName : null;
    }

    public string? SaveFile(string title, string filter, string defaultName, string? initialFolder = null)
    {
        if (AutomationSaveFolder is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            var ext = filter.Contains("*.zip") ? ".zip" : filter.Contains("*.json") ? ".json" : ".xlsx";
            return Path.Combine(folder, Path.GetFileNameWithoutExtension(defaultName) + (Path.HasExtension(defaultName) ? Path.GetExtension(defaultName) : ext));
        }
        var dlg = new SaveFileDialog { Title = title, Filter = filter, FileName = defaultName, AddExtension = true, OverwritePrompt = true };
        if (initialFolder is not null && Directory.Exists(initialFolder)) dlg.InitialDirectory = initialFolder;
        return (Owner is { } o ? dlg.ShowDialog(o) : dlg.ShowDialog()) == true ? dlg.FileName : null;
    }

    public string? PromptPassword(string title, string message, bool confirm, bool allowEmpty)
    {
        if (AutoConfirm) return string.Empty;
        var w = new Views.PasswordDialog(title, message, confirm, allowEmpty) { Owner = Owner };
        return w.ShowDialog() == true ? w.Password : null;
    }
}
