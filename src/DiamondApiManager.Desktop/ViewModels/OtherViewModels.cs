using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Common;
using DiamondApiManager.Application.Files;
using DiamondApiManager.Application.Upload;
using DiamondApiManager.Desktop.Services;
using DiamondApiManager.Domain.Companies;

namespace DiamondApiManager.Desktop.ViewModels;

// =====================================================================================  API history

public sealed record Option<T>(string Text, T? Value);

public sealed partial class HistoryViewModel(IApiHistoryStore history, ICompanyRepository repo, DiamondFileService files, IDialogService dialogs, IAppPaths paths) : PageViewModel
{
    public override string Title => "API History";
    public override string Subtitle => "Every request, upload and error – credentials are always removed";

    public ObservableCollection<Option<Guid?>> CompanyOptions { get; } = [];
    public IReadOnlyList<Option<HistoryCategory?>> CategoryOptions { get; } =
        [new("All operations", null), .. Enum.GetValues<HistoryCategory>().Select(c => new Option<HistoryCategory?>(EnumTextConverter.Text(c), c))];
    public IReadOnlyList<Option<HistoryStatus?>> StatusOptions { get; } =
        [new("Any status", null), .. Enum.GetValues<HistoryStatus>().Select(s => new Option<HistoryStatus?>(s.ToString(), s))];

    [ObservableProperty] private Option<Guid?>? _company;
    [ObservableProperty] private Option<HistoryCategory?>? _category;
    [ObservableProperty] private Option<HistoryStatus?>? _status;
    [ObservableProperty] private DateTime? _fromDate = DateTime.Today.AddDays(-30);
    [ObservableProperty] private DateTime? _toDate;
    [ObservableProperty] private string? _diamondCode;
    [ObservableProperty] private string? _text;
    public ObservableCollection<ApiHistoryEntry> Entries { get; } = [];
    [ObservableProperty] private ApiHistoryEntry? _selected;
    [ObservableProperty] private string _countText = "";

    public string? SelectedRequest => Selected is null ? null :
        $"{Selected.Method} {Selected.Url}{Environment.NewLine}{Selected.RequestHeaders}{Environment.NewLine}{Environment.NewLine}{JsonDefaults.TryPretty(Selected.RequestBody)}".Trim();
    public string? SelectedResponse => Selected is null ? null :
        (Selected.StatusCode is { } c ? $"HTTP {c}  ·  {Selected.DurationMs:N0} ms{Environment.NewLine}{Environment.NewLine}" : "") + JsonDefaults.TryPretty(Selected.ResponseBody);

    partial void OnSelectedChanged(ApiHistoryEntry? value)
    {
        OnPropertyChanged(nameof(SelectedRequest));
        OnPropertyChanged(nameof(SelectedResponse));
    }

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        CompanyOptions.Clear();
        CompanyOptions.Add(new("All companies", null));
        foreach (var c in await repo.GetAllAsync()) CompanyOptions.Add(new(c.Name, c.Id));
        Company = CompanyOptions.FirstOrDefault(o => parameter is Guid g && o.Value == g) ?? CompanyOptions[0];
        Category ??= CategoryOptions[0];
        Status ??= StatusOptions[0];
        await SearchAsync();
    }

    [RelayCommand]
    private Task SearchAsync() => RunBusyAsync("Searching…", async () =>
    {
        var result = await history.QueryAsync(Query());
        Entries.Clear();
        foreach (var e in result) Entries.Add(e);
        CountText = result.Count >= 2000 ? "Showing the newest 2,000 entries – narrow the filters to see older ones." : $"{result.Count:N0} entries";
        Selected = Entries.FirstOrDefault();
    });

    private HistoryQuery Query() => new()
    {
        CompanyId = Company?.Value,
        Category = Category?.Value,
        Status = Status?.Value,
        From = FromDate is { } f ? new DateTimeOffset(f.Date) : null,
        To = ToDate is { } t ? new DateTimeOffset(t.Date.AddDays(1).AddTicks(-1)) : null,
        DiamondCode = DiamondCode,
        Text = Text
    };

    [RelayCommand]
    private async Task ResetFiltersAsync()
    {
        Company = CompanyOptions.FirstOrDefault();
        Category = CategoryOptions[0];
        Status = StatusOptions[0];
        FromDate = DateTime.Today.AddDays(-30);
        ToDate = null;
        DiamondCode = Text = null;
        await SearchAsync();
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        var path = dialogs.SaveFile("Export history", DialogService.ExcelFilter, $"api-history-{DateTime.Now:yyyyMMdd-HHmm}.xlsx", paths.ExportsDir);
        if (path is null) return;
        await RunBusyAsync("Exporting…", async () =>
        {
            var t = new TabularData
            {
                Name = "API History",
                Headers = ["Time", "Company", "Operation", "Status", "HTTP", "Duration (ms)", "Records", "Succeeded", "Failed", "Test", "Message", "URL", "Diamond codes"],
                NumericColumns = [4, 5, 6, 7, 8]
            };
            foreach (var e in Entries)
            {
                t.Highlights[t.Rows.Count] = e.Status switch { HistoryStatus.Failed => RowHighlight.Error, HistoryStatus.Success => RowHighlight.None, _ => RowHighlight.Warning };
                t.Rows.Add([
                    e.Timestamp.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), e.CompanyName, EnumTextConverter.Text(e.Category), e.Status.ToString(),
                    e.StatusCode?.ToString(CultureInfo.InvariantCulture), e.DurationMs.ToString(CultureInfo.InvariantCulture),
                    e.RecordCount.ToString(CultureInfo.InvariantCulture), e.SuccessCount.ToString(CultureInfo.InvariantCulture), e.FailedCount.ToString(CultureInfo.InvariantCulture),
                    e.TestMode ? "Yes" : null, e.Message, e.Url, string.Join(", ", e.DiamondCodes.Take(50))
                ]);
            }
            await files.WriteSheetsAsync(path, [t]);
            ShowBanner($"Exported {Entries.Count:N0} entries to {path}", BannerKind.Success);
        });
    }

    [RelayCommand]
    private void OpenLogsFolder() => AppInfo.OpenFolder(paths.LogsDir);
}

// =====================================================================================  reports

public sealed partial class ReportsViewModel(IUploadSessionStore sessions, DiamondFileService files, IDialogService dialogs, IAppPaths paths) : PageViewModel
{
    public override string Title => "Reports";
    public override string Subtitle => "Results of every upload – open one to see each record and export it";

    public ObservableCollection<UploadSession> Sessions { get; } = [];
    [ObservableProperty] private UploadSession? _selected;
    [ObservableProperty] private bool _includeTests;

    public override Task OnNavigatedToAsync(object? parameter) => LoadAsync();
    partial void OnIncludeTestsChanged(bool value) => _ = LoadAsync();

    [RelayCommand]
    private Task LoadAsync() => RunBusyAsync("Loading…", async () =>
    {
        var list = await sessions.ListAsync(300);
        Sessions.Clear();
        foreach (var s in list.Where(s => IncludeTests || !s.TestMode)) Sessions.Add(s);
        Selected = Sessions.FirstOrDefault();
    });

    [RelayCommand]
    private async Task ExportAsync()
    {
        if (Selected is null) return;
        var path = dialogs.SaveFile("Export upload report", "Excel workbook (*.xlsx)|*.xlsx",
            $"upload-report-{Selected.StartedAt.LocalDateTime:yyyyMMdd-HHmm}.xlsx", paths.ExportsDir);
        if (path is null) return;
        await RunBusyAsync("Exporting…", async () =>
        {
            await files.ExportUploadReportAsync(path, Selected);
            ShowBanner($"Report saved to {path}", BannerKind.Success);
        });
    }

    [RelayCommand]
    private void OpenExportsFolder() => AppInfo.OpenFolder(paths.ExportsDir);
}

// =====================================================================================  backup & restore

public sealed partial class BackupViewModel(IBackupService backup, ICompanyRepository repo, ISettingsStore settings, IDialogService dialogs, IAppPaths paths, AppState state) : PageViewModel
{
    public override string Title => "Backup & Restore";
    public override string Subtitle => "Keep a safe copy of your companies, mappings and settings – or move them to another computer";

    [ObservableProperty] private string _lastBackupText = "";
    public string DataFolder => paths.DataRoot;

    public override Task OnNavigatedToAsync(object? parameter)
    {
        LastBackupText = settings.Current.LastBackupAt is { } at
            ? $"Last backup: {at.LocalDateTime:dd MMM yyyy HH:mm}"
            : "No backup has been made yet. We recommend making one now and after every configuration change.";
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task CreateBackupAsync()
    {
        var path = dialogs.SaveFile("Save backup", "Backup file (*.zip)|*.zip", $"DiamondApiManager-backup-{DateTime.Now:yyyyMMdd-HHmm}.zip", paths.BackupsDir);
        if (path is null) return;
        var password = dialogs.PromptPassword("Protect credentials",
            "To include API keys, passwords and tokens in the backup, choose a backup password (you will need it to restore).\n\n" +
            "Leave empty to make a backup WITHOUT credentials (you would re-enter them after restoring).", confirm: true, allowEmpty: true);
        if (password is null) return;
        await RunBusyAsync("Creating backup…", async () =>
        {
            var r = await backup.CreateBackupAsync(path, password.Length == 0 ? null : password);
            await OnNavigatedToAsync(null);
            ShowBanner($"Backup saved: {r.Path} ({r.Companies} companies; credentials {(r.SecretsIncluded ? "included, password-protected" : "not included")}).", BannerKind.Success);
        });
    }

    [RelayCommand]
    private async Task RestoreAsync()
    {
        var path = dialogs.OpenFile("Choose a backup to restore", "Backup file (*.zip)|*.zip", paths.BackupsDir);
        if (path is null) return;
        string? password = null;
        try
        {
            if (await backup.BackupHasSecretsAsync(path))
            {
                password = dialogs.PromptPassword("Backup password", "This backup contains password-protected credentials. Enter the backup password (or leave empty to restore without credentials).", confirm: false, allowEmpty: true);
                if (password is null) return;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            ShowBanner("This file is not a valid backup: " + ex.Message, BannerKind.Error);
            return;
        }
        if (!dialogs.Confirm("Restore backup",
                "Restoring replaces your current companies, mappings, settings and history with the backup.\n\n" +
                "A safety copy of the current data is made first (in the Backups folder). Continue?", dangerous: true))
            return;
        Shell.CloseBanners("companies", "api", "mapping", "backup"); // e.g. "… was saved": no longer true
        await RunBusyAsync("Restoring…", async () =>
        {
            var r = await backup.RestoreAsync(path, string.IsNullOrEmpty(password) ? null : password);
            state.NotifyCompaniesChanged();
            ShowBanner(r.Message + (r.SafetyBackupPath is null ? "" : $" Safety copy of the previous data: {r.SafetyBackupPath}"),
                r.Success ? BannerKind.Success : BannerKind.Error);
        });
    }

    [RelayCommand]
    private async Task ExportConfigAsync()
    {
        var path = dialogs.SaveFile("Export company configuration", "Configuration file (*.json)|*.json", $"companies-{DateTime.Now:yyyyMMdd}.json", paths.ExportsDir);
        if (path is null) return;
        var password = dialogs.PromptPassword("Include credentials?",
            "Enter a password to include credentials (encrypted). Leave empty to export without credentials.", confirm: true, allowEmpty: true);
        if (password is null) return;
        await RunBusyAsync("Exporting…", async () =>
        {
            await backup.ExportConfigurationAsync(path, [], password.Length == 0 ? null : password);
            ShowBanner($"Configuration of all companies exported to {path}", BannerKind.Success);
        });
    }

    [RelayCommand]
    private async Task ImportConfigAsync()
    {
        var path = dialogs.OpenFile("Import company configuration", "Configuration file (*.json)|*.json");
        if (path is null) return;
        var password = dialogs.PromptPassword("Configuration password",
            "If the file contains password-protected credentials, enter the password. Otherwise leave empty.", confirm: false, allowEmpty: true);
        if (password is null) return;
        var overwrite = dialogs.Confirm("Existing companies",
            "If a company in the file already exists here (same code), should it be REPLACED by the imported version?\n\nYes = replace, No = keep the existing one.");
        await RunBusyAsync("Importing…", async () =>
        {
            var r = await backup.ImportConfigurationAsync(path, password.Length == 0 ? null : password, overwrite);
            repo.Reload();
            state.NotifyCompaniesChanged();
            ShowBanner(string.Join(" ", r.Messages) + (r.Added + r.Updated > 0 && !r.SecretsImported ? " Remember to enter the credentials in API Configuration." : ""),
                r.Added + r.Updated > 0 ? BannerKind.Success : BannerKind.Warning);
        });
    }

    [RelayCommand] private void OpenDataFolder() => AppInfo.OpenFolder(paths.DataRoot);
    [RelayCommand] private void OpenBackupsFolder() => AppInfo.OpenFolder(paths.BackupsDir);
}

// =====================================================================================  settings

public sealed partial class SettingsViewModel(ISettingsStore settings, ThemeService theme, IApiHistoryStore history, IAppPaths paths) : PageViewModel
{
    public override string Title => "Settings";
    public override string Subtitle => "Appearance and housekeeping";

    public string[] Themes { get; } = ["Light", "Dark"];
    [ObservableProperty] private string _selectedTheme = "Light";
    [ObservableProperty] private int _retentionDays = 180;
    [ObservableProperty] private bool _confirmBeforeUpload = true;
    public string DataFolder => paths.DataRoot;
    public string LogsFolder => paths.LogsDir;
    private bool _loading;

    public override Task OnNavigatedToAsync(object? parameter)
    {
        _loading = true;
        SelectedTheme = theme.Current;
        RetentionDays = settings.Current.HistoryRetentionDays;
        ConfirmBeforeUpload = settings.Current.ConfirmBeforeUpload;
        _loading = false;
        return Task.CompletedTask;
    }

    partial void OnSelectedThemeChanged(string value)
    {
        if (!_loading) _ = theme.SetAsync(value);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var s = settings.Current;
        s.HistoryRetentionDays = Math.Clamp(RetentionDays, 7, 3650);
        s.ConfirmBeforeUpload = ConfirmBeforeUpload;
        await settings.SaveAsync(s);
        RetentionDays = s.HistoryRetentionDays;
        ShowBanner("Settings saved.", BannerKind.Success);
    }

    [RelayCommand]
    private async Task PruneAsync()
    {
        var removed = await history.PruneAsync(RetentionDays);
        ShowBanner(removed == 0 ? "Nothing to clean up." : $"Removed {removed} old history file(s).", BannerKind.Success);
    }

    [RelayCommand] private void OpenLogs() => AppInfo.OpenFolder(paths.LogsDir);
    [RelayCommand] private void OpenData() => AppInfo.OpenFolder(paths.DataRoot);
}

public sealed class AboutViewModel(IAppPaths paths) : PageViewModel
{
    public override string Title => "About";
    public override string Subtitle => "Diamond API Manager";
    public string Version => AppInfo.Version;
    public string DataFolder => paths.DataRoot;
    public string Runtime => System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription + " · " +
                             System.Runtime.InteropServices.RuntimeInformation.OSDescription;
}
