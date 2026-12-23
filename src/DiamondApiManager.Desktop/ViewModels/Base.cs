using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiamondApiManager.Desktop.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DiamondApiManager.Desktop.ViewModels;

public enum BannerKind
{
    Info,
    Success,
    Warning,
    Error
}

/// <summary>Base for every page: title, busy state and a single message banner.</summary>
public abstract partial class PageViewModel : ObservableObject
{
    public abstract string Title { get; }
    public abstract string Subtitle { get; }

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string? _busyText;
    [ObservableProperty] private string? _bannerText;
    [ObservableProperty] private BannerKind _bannerKind;

    public virtual Task OnNavigatedToAsync(object? parameter) => Task.CompletedTask;

    /// <summary>Opens the page; a problem (e.g. a locked data file) is shown instead of being lost.</summary>
    public async Task OpenAsync(object? parameter)
    {
        try { await OnNavigatedToAsync(parameter); }
        catch (Exception ex) { ShowBanner(ex.Message, BannerKind.Error); }
    }

    protected void ShowBanner(string text, BannerKind kind = BannerKind.Info)
    {
        BannerKind = kind;
        BannerText = text;
    }

    [RelayCommand]
    private void CloseBanner() => BannerText = null;

    /// <summary>Runs work with the busy indicator; unexpected errors become a friendly banner instead of a crash.</summary>
    protected async Task RunBusyAsync(string text, Func<Task> work)
    {
        IsBusy = true;
        BusyText = text;
        try { await work(); }
        catch (OperationCanceledException) { ShowBanner("Cancelled.", BannerKind.Warning); }
        catch (Exception ex) { ShowBanner(ex.Message, BannerKind.Error); }
        finally { IsBusy = false; BusyText = null; }
    }

    protected static MainViewModel Shell => App.Services.GetRequiredService<MainViewModel>();
}

public sealed partial class NavItem(string key, string title, string glyph) : ObservableObject
{
    public string Key { get; } = key;
    public string Title { get; } = title;
    public string Glyph { get; } = glyph;
    public string AutomationId => "Nav_" + Key;
}

public sealed partial class MainViewModel : ObservableObject
{
    private readonly IServiceProvider _services;

    public ObservableCollection<NavItem> NavItems { get; } =
    [
        new("dashboard", "Dashboard", "\uE80F"),
        new("companies", "Companies", "\uE716"),
        new("api", "API Configuration", "\uE713"),
        new("download", "Download Diamonds", "\uE896"),
        new("upload", "Upload Diamonds", "\uE898"),
        new("mapping", "Field Mapping", "\uE8AB"),
        new("history", "API History", "\uE81C"),
        new("reports", "Reports", "\uE9F9"),
        new("backup", "Backup & Restore", "\uE78C"),
        new("settings", "Settings", "\uE115"),
        new("about", "About", "\uE946"),
    ];

    [ObservableProperty] private NavItem? _selectedNav;
    [ObservableProperty] private PageViewModel? _currentPage;

    public string Version => "Version " + AppInfo.Version;
    public string DataFolder { get; }

    private object? _pendingParameter;
    private bool _suppressNavigate;

    public MainViewModel(IServiceProvider services, DiamondApiManager.Application.Abstractions.IAppPaths paths)
    {
        _services = services;
        DataFolder = paths.DataRoot;
        SelectedNav = NavItems[0];
    }

    partial void OnSelectedNavChanged(NavItem? value)
    {
        if (value is null || _suppressNavigate) return;
        var parameter = _pendingParameter;
        _pendingParameter = null;
        CurrentPage = Resolve(value.Key);
        _ = CurrentPage.OpenAsync(parameter);
    }

    /// <summary>Navigate to a page, optionally passing a parameter (e.g. a company id).</summary>
    public void Navigate(string key, object? parameter = null)
    {
        var item = NavItems.First(n => n.Key == key);
        if (ReferenceEquals(item, SelectedNav))
        {
            _ = CurrentPage?.OpenAsync(parameter);
            return;
        }
        _pendingParameter = parameter;
        SelectedNav = item;
    }

    public void CloseBanners(params string[] keys)
    {
        foreach (var key in keys) Resolve(key).BannerText = null;
    }

    [RelayCommand]
    private void Go(string key) => Navigate(key);

    private PageViewModel Resolve(string key) => key switch
    {
        "dashboard" => _services.GetRequiredService<DashboardViewModel>(),
        "companies" => _services.GetRequiredService<CompaniesViewModel>(),
        "api" => _services.GetRequiredService<ApiConfigViewModel>(),
        "download" => _services.GetRequiredService<DownloadViewModel>(),
        "upload" => _services.GetRequiredService<UploadViewModel>(),
        "mapping" => _services.GetRequiredService<MappingViewModel>(),
        "history" => _services.GetRequiredService<HistoryViewModel>(),
        "reports" => _services.GetRequiredService<ReportsViewModel>(),
        "backup" => _services.GetRequiredService<BackupViewModel>(),
        "settings" => _services.GetRequiredService<SettingsViewModel>(),
        "about" => _services.GetRequiredService<AboutViewModel>(),
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, null)
    };

    /// <summary>Used by the smoke test to visit every page.</summary>
    public async Task VisitAsync(NavItem item)
    {
        _suppressNavigate = true;
        SelectedNav = item;
        _suppressNavigate = false;
        CurrentPage = Resolve(item.Key);
        await CurrentPage.OnNavigatedToAsync(null);
    }
}
