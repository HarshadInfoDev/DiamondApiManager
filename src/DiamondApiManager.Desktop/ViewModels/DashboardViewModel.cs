using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiamondApiManager.Application.Abstractions;

namespace DiamondApiManager.Desktop.ViewModels;

public sealed record ActivityItem(DateTimeOffset Time, string Company, string Text, HistoryStatus Status)
{
    public string TimeText => Time.LocalDateTime.ToString("dd MMM HH:mm");
}

public sealed record CompanyHealth(string Name, string Code, bool Active, string GetText, HistoryStatus? GetStatus, string PostText, HistoryStatus? PostStatus);

public sealed partial class DashboardViewModel(ICompanyRepository companies, IApiHistoryStore history) : PageViewModel
{
    public override string Title => "Dashboard";
    public override string Subtitle => "Overview of your company integrations and recent activity";

    [ObservableProperty] private int _totalCompanies;
    [ObservableProperty] private int _activeCompanies;
    [ObservableProperty] private int _totalDownloaded;
    [ObservableProperty] private int _totalUploaded;
    [ObservableProperty] private int _successfulUploads;
    [ObservableProperty] private int _failedUploads;
    [ObservableProperty] private string _uploadSuccessRate = "–";
    [ObservableProperty] private bool _hasCompanies;

    public ObservableCollection<ActivityItem> RecentGets { get; } = [];
    public ObservableCollection<ActivityItem> RecentPosts { get; } = [];
    public ObservableCollection<ActivityItem> RecentErrors { get; } = [];
    public ObservableCollection<CompanyHealth> Health { get; } = [];

    public override Task OnNavigatedToAsync(object? parameter) => RefreshAsync();

    [RelayCommand]
    private Task RefreshAsync() => RunBusyAsync("Loading…", async () =>
    {
        var list = await companies.GetAllAsync();
        var entries = await history.QueryAsync(new HistoryQuery { From = DateTimeOffset.Now.AddDays(-365), Max = 20_000 });
        var live = entries.Where(e => !e.TestMode).ToList();

        TotalCompanies = list.Count;
        ActiveCompanies = list.Count(c => c.IsActive);
        HasCompanies = list.Count > 0;
        TotalDownloaded = live.Where(e => e.Category == HistoryCategory.Download).Sum(e => e.RecordCount);
        var uploads = live.Where(e => e.Category == HistoryCategory.Upload && e.Method == "POST").ToList(); // one summary entry per upload run
        TotalUploaded = uploads.Sum(e => e.RecordCount);
        SuccessfulUploads = uploads.Sum(e => e.SuccessCount);
        FailedUploads = uploads.Sum(e => e.FailedCount);
        UploadSuccessRate = SuccessfulUploads + FailedUploads == 0 ? "–" : $"{100.0 * SuccessfulUploads / (SuccessfulUploads + FailedUploads):0.#}%";

        Fill(RecentGets, entries.Where(e => e.Category is HistoryCategory.Download));
        Fill(RecentPosts, entries.Where(e => e.Category == HistoryCategory.Upload && e.Method == "POST"));
        Fill(RecentErrors, entries.Where(e => e.Status == HistoryStatus.Failed));

        Health.Clear();
        foreach (var c in list.Take(12))
        {
            var lastGet = entries.FirstOrDefault(e => e.CompanyId == c.Id && e.Category == HistoryCategory.Download); // one summary per download run
            var lastPost = entries.FirstOrDefault(e => e.CompanyId == c.Id && e.Category == HistoryCategory.Upload && e.Method == "POST" && !e.TestMode); // upload run summary
            Health.Add(new CompanyHealth(c.Name, c.Code, c.IsActive,
                !c.HasGet ? "No GET API" : lastGet is null ? "Not used yet" : $"{lastGet.Status} · {lastGet.Timestamp.LocalDateTime:dd MMM HH:mm}",
                c.HasGet ? lastGet?.Status : null,
                !c.HasPost ? "No POST API" : lastPost is null ? "Not used yet" : $"{lastPost.Status} · {lastPost.Timestamp.LocalDateTime:dd MMM HH:mm}",
                c.HasPost ? lastPost?.Status : null));
        }
    });

    private static void Fill(ObservableCollection<ActivityItem> target, IEnumerable<ApiHistoryEntry> source)
    {
        target.Clear();
        foreach (var e in source.Take(6))
            target.Add(new ActivityItem(e.Timestamp, e.CompanyName ?? "–", (e.TestMode ? "[TEST] " : "") + (e.Message ?? ""), e.Status));
    }

    [RelayCommand] private void GoDownload() => Shell.Navigate("download");
    [RelayCommand] private void GoUpload() => Shell.Navigate("upload");
    [RelayCommand] private void GoCompanies() => Shell.Navigate("companies");
    [RelayCommand] private void GoApi() => Shell.Navigate("api");
    [RelayCommand] private void GoLogs() => Shell.Navigate("history");
    [RelayCommand] private void AddCompany() => Shell.Navigate("companies", "new");
}
