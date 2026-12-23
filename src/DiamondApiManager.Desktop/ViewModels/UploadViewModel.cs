using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Files;
using DiamondApiManager.Application.Mapping;
using DiamondApiManager.Application.Upload;
using DiamondApiManager.Desktop.Services;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Mapping;

namespace DiamondApiManager.Desktop.ViewModels;

public sealed partial class ColumnMappingRow : ObservableObject
{
    public string Header { get; init; } = "";
    public int Index { get; init; }
    public string? Sample { get; init; }
    [ObservableProperty] private string? _canonicalField;
}

public enum UploadStep
{
    ChooseFile,
    MapColumns,
    Review,
    Results
}

/// <summary>Upload wizard: company → file → column mapping → review/validate → JSON preview → confirm → send → results.</summary>
public sealed partial class UploadViewModel(
    ICompanyRepository repo, DiamondFileService files, UploadService upload, ISettingsStore settings,
    IDialogService dialogs, IAppPaths paths, AppState state) : PageViewModel
{
    public override string Title => "Upload Diamonds";
    public override string Subtitle => "Send diamonds from an Excel/CSV file (or your last download) to a company";

    public ObservableCollection<Company> Companies { get; } = [];
    [ObservableProperty] private Company? _selectedCompany;
    [ObservableProperty] private UploadStep _step = UploadStep.ChooseFile;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FileName))] private string? _filePath;
    public string? FileName => Path.GetFileName(FilePath);
    [ObservableProperty] private string? _companyNote;

    // step 2
    public ObservableCollection<ColumnMappingRow> Columns { get; } = [];
    public static IReadOnlyList<string?> FieldChoices { get; } = [null, .. CanonicalFields.All.Select(f => f.Name)];
    private TabularData? _table;

    // step 3
    public ObservableCollection<UploadRecord> Records { get; } = [];
    [ObservableProperty] private string? _jsonPreview;
    [ObservableProperty] private int _readyCount;
    [ObservableProperty] private int _invalidCount;
    [ObservableProperty] private int _skippedCount;
    [ObservableProperty] private bool _testMode;
    [ObservableProperty] private bool _allowResend;
    [ObservableProperty] private bool _companyHasTestMode;
    private UploadSession? _session;
    private List<Diamond> _diamonds = [];
    private string _sourceName = "";

    // step 4
    [ObservableProperty] private bool _isSending;
    [ObservableProperty] private string? _progressText;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private int _resultTotal;
    [ObservableProperty] private int _resultSuccess;
    [ObservableProperty] private int _resultFailed;
    [ObservableProperty] private int _resultUnknown;
    [ObservableProperty] private int _resultPending;
    [ObservableProperty] private int _resultSkipped;
    [ObservableProperty] private string? _resultTime;
    [ObservableProperty] private int _safeRetryCount;
    private CancellationTokenSource? _cts;

    public bool IsChooseFile => Step == UploadStep.ChooseFile;
    public bool IsMapColumns => Step == UploadStep.MapColumns;
    public bool IsReview => Step == UploadStep.Review;
    public bool IsResults => Step == UploadStep.Results;
    public bool HasDownloaded => state.DownloadedDiamonds.Count > 0;
    public string DownloadedText => HasDownloaded ? $"Use the {state.DownloadedDiamonds.Count:N0} diamonds downloaded from {state.DownloadedFrom} (with your prices)" : "";

    partial void OnStepChanged(UploadStep value)
    {
        OnPropertyChanged(nameof(IsChooseFile));
        OnPropertyChanged(nameof(IsMapColumns));
        OnPropertyChanged(nameof(IsReview));
        OnPropertyChanged(nameof(IsResults));
    }

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        var keep = SelectedCompany?.Id;
        Companies.Clear();
        foreach (var c in (await repo.GetAllAsync()).Where(c => c.IsActive && c.HasPost)) Companies.Add(c);
        SelectedCompany = Companies.FirstOrDefault(c => c.Id == keep) ?? Companies.FirstOrDefault();
        OnPropertyChanged(nameof(HasDownloaded));
        OnPropertyChanged(nameof(DownloadedText));
        if (Companies.Count == 0)
            ShowBanner("No active company has an upload (POST) API yet. Set one up in API Configuration.", BannerKind.Info);
        if (parameter is "downloaded" && !IsSending) await UseDownloadedAsync();
    }

    partial void OnSelectedCompanyChanged(Company? value)
    {
        CompanyHasTestMode = value?.PostApi?.Payload.HasTestMode ?? false;
        if (!CompanyHasTestMode) TestMode = false;
        CompanyNote = value?.PostApi is { } p
            ? $"{value.Name} receives: {EnumTextConverter.Text(p.Payload.Mode).ToLowerInvariant()}" +
              (p.Payload.Mode == PayloadMode.SingleObject ? "." : $", up to {p.Payload.BatchSize} per request.") +
              (CompanyHasTestMode ? " Test mode is available." : " No test mode is configured.")
            : null;
        // Coming back to this page reloads the companies; that must not replace the results (and lose the "Not confirmed" records).
        if (Step == UploadStep.Results && (value is null || value.Id == _session?.CompanyId)) return;
        if (Step != UploadStep.ChooseFile && !IsSending && _diamonds.Count > 0) _ = PrepareAsync();
    }

    // ------------------------------------------------------------------ step 1: choose data

    [RelayCommand]
    private async Task BrowseAsync()
    {
        var path = dialogs.OpenFile("Choose the Excel or CSV file to upload", DialogService.ImportFilter, settings.Current.LastImportFolder);
        if (path is not null) await LoadFileAsync(path);
    }

    /// <summary>Also used for drag-and-drop.</summary>
    public async Task LoadFileAsync(string path)
    {
        if (!(path.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)))
        {
            ShowBanner("Only Excel (.xlsx) and CSV (.csv) files can be uploaded.", BannerKind.Warning);
            return;
        }
        await RunBusyAsync("Reading file…", async () =>
        {
            _table = await files.ReadAsync(path);
            FilePath = path;
            _sourceName = Path.GetFileName(path);
            var s = settings.Current;
            s.LastImportFolder = Path.GetDirectoryName(path);
            await settings.SaveAsync(s);
            if (_table.Headers.Count == 0 || _table.Rows.Count == 0)
            {
                ShowBanner("The file is empty or has no header row.", BannerKind.Warning);
                return;
            }
            Columns.Clear();
            foreach (var c in DiamondFileService.SuggestColumns(_table, SelectedCompany?.PostApi?.Mapping))
                Columns.Add(new ColumnMappingRow { Header = c.Header, Index = c.Index, Sample = c.SampleValue, CanonicalField = c.CanonicalField });
            var recognised = Columns.Count(c => c.CanonicalField is not null);
            ShowBanner($"Read {_table.Rows.Count:N0} rows. {recognised} of {Columns.Count} columns were recognised automatically – please check the column mapping.", BannerKind.Info);
            Step = UploadStep.MapColumns;
        });
    }

    [RelayCommand]
    private async Task UseDownloadedAsync()
    {
        if (!HasDownloaded) return;
        _diamonds = state.DownloadedDiamonds;
        _sourceName = "Downloaded from " + state.DownloadedFrom;
        FilePath = null;
        await PrepareAsync();
    }

    [RelayCommand]
    private async Task CreateTemplateAsync(string? kind)
    {
        var forCompany = kind == "company" && SelectedCompany is not null;
        var name = forCompany ? $"{SelectedCompany!.Code}-upload-template.xlsx" : "diamond-upload-template.xlsx";
        var path = dialogs.SaveFile("Save Excel template", "Excel workbook (*.xlsx)|*.xlsx", name, paths.TemplatesDir);
        if (path is null) return;
        await RunBusyAsync("Creating template…", async () =>
        {
            await files.WriteSheetsAsync(path, forCompany ? DiamondFileService.CompanyTemplate(SelectedCompany!) : DiamondFileService.GenericTemplate());
            ShowBanner($"Template saved to {path}. Fill one diamond per row, then choose the file here.", BannerKind.Success);
        });
    }

    // ------------------------------------------------------------------ step 2: map columns

    [RelayCommand]
    private async Task ConfirmColumnsAsync()
    {
        if (_table is null) return;
        var mapping = Columns.Select(c => new ColumnMapping { Header = c.Header, Index = c.Index, CanonicalField = c.CanonicalField }).ToList();
        var required = SelectedCompany?.PostApi is { } p ? MappingEngine.RequiredFields(p.Mapping)
            .Select(f => f == CanonicalFields.FinalPrice ? CanonicalFields.Price : f).Distinct().ToList() : [];
        var hasFinal = mapping.Any(m => m.CanonicalField == CanonicalFields.FinalPrice);
        if (hasFinal) required.Remove(CanonicalFields.Price);
        var result = DiamondFileService.Convert(_table, mapping, required, _sourceName);
        if (result.FileErrors.Count > 0)
        {
            ShowBanner(string.Join(" ", result.FileErrors), BannerKind.Error);
            return;
        }
        _diamonds = result.Diamonds;
        await PrepareAsync();
    }

    [RelayCommand]
    private void Back()
    {
        if (IsSending) return;
        Step = Step switch
        {
            UploadStep.Review when _table is not null => UploadStep.MapColumns,
            UploadStep.Results => UploadStep.Review,
            _ => UploadStep.ChooseFile
        };
    }

    [RelayCommand]
    private void StartOver()
    {
        if (IsSending) return;
        _table = null;
        _diamonds = [];
        _session = null;
        FilePath = null;
        Columns.Clear();
        Records.Clear();
        JsonPreview = null;
        BannerText = null;
        Step = UploadStep.ChooseFile;
    }

    // ------------------------------------------------------------------ step 3: review

    private async Task PrepareAsync()
    {
        if (SelectedCompany is null) { ShowBanner("Choose the destination company first.", BannerKind.Warning); return; }
        await RunBusyAsync("Checking records…", async () =>
        {
            var company = SelectedCompany;
            _session = await upload.PrepareAsync(company, _diamonds, new UploadOptions { TestMode = TestMode, AllowResendOfAccepted = AllowResend, AllowResendOfUnconfirmed = AllowResend, SourceFile = _sourceName });
            Records.Clear();
            foreach (var r in _session.Records) Records.Add(r);
            ReadyCount = _session.PendingCount;
            InvalidCount = _session.Records.Count(r => r.Status == UploadRecordStatus.Invalid);
            SkippedCount = _session.SkippedCount;
            var bodies = upload.BuildRequestBodies(company, _session);
            JsonPreview = bodies.Count == 0 ? "(nothing to send)"
                : bodies[0] + (bodies.Count > 1 ? $"{Environment.NewLine}{Environment.NewLine}… plus {bodies.Count - 1:N0} more request(s) in the same format" : "");
            Step = UploadStep.Review;
            var unconfirmed = _session.Records.Count(r => r.SkippedAsUnconfirmed);
            ShowBanner($"{ReadyCount:N0} records ready to upload to {company.Name}" +
                       (InvalidCount > 0 ? $", {InvalidCount:N0} have problems and will NOT be sent (see the Message column)" : "") +
                       (SkippedCount > 0 ? $", {SkippedCount:N0} were already sent with identical data and will be skipped" : "") + "." +
                       (unconfirmed > 0 ? $" {unconfirmed:N0} of these were never confirmed by {company.Name}: ask the company, and tick 'Send again' only if they did not arrive." : ""),
                InvalidCount > 0 || unconfirmed > 0 ? BannerKind.Warning : BannerKind.Info);
        });
    }

    partial void OnTestModeChanged(bool value) { if (Step == UploadStep.Review && !IsSending) _ = PrepareAsync(); }
    partial void OnAllowResendChanged(bool value) { if (Step == UploadStep.Review && !IsSending) _ = PrepareAsync(); }

    [RelayCommand]
    private async Task ExportProblemsAsync()
    {
        if (_session is null) return;
        var path = dialogs.SaveFile("Save validation report", "Excel workbook (*.xlsx)|*.xlsx", $"validation-{DateTime.Now:yyyyMMdd-HHmm}.xlsx", paths.ExportsDir);
        if (path is null) return;
        await RunBusyAsync("Saving…", async () =>
        {
            await files.ExportUploadReportAsync(path, _session);
            ShowBanner($"Report saved to {path}", BannerKind.Success);
        });
    }

    // ------------------------------------------------------------------ step 4: send

    [RelayCommand]
    private async Task UploadAsync()
    {
        if (_session is null || SelectedCompany is null || IsSending) return;
        if (ReadyCount == 0) { ShowBanner("There is nothing to upload.", BannerKind.Warning); return; }
        var company = SelectedCompany;
        var maybeStored = _session.Records.Count(r => r.Status == UploadRecordStatus.Pending && r.EarlierUnconfirmedAt is not null && r.RepeatBatch is null);
        var what = TestMode ? "a TEST upload (no live inventory is created)" : "a LIVE upload";
        var payload = company.PostApi?.Payload;
        var noRule = !TestMode && string.IsNullOrWhiteSpace(payload?.SuccessFlagPath) && string.IsNullOrWhiteSpace(payload?.RecordResultsPath);
        if (!dialogs.Confirm("Confirm upload",
                $"Send {ReadyCount:N0} diamonds to {company.Name}?\n\nThis is {what}." +
                (InvalidCount > 0 ? $"\n{InvalidCount:N0} records with problems will not be sent." : "") +
                (noRule ? $"\n\nPLEASE NOTE: API Configuration does not say how {company.Name} confirms an upload (success flag or per-diamond results). " +
                          "The result can only be judged by the wording of the answer, so check with the company that the diamonds arrived." : "") +
                (maybeStored > 0 ? $"\n\nWARNING: {maybeStored:N0} of them were sent before and never confirmed. If {company.Name} did receive them, they will be there twice." : ""),
                dangerous: maybeStored > 0))
            return;

        IsSending = true;
        BannerText = null;
        ProgressValue = 0;
        _cts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<UploadProgress>(p =>
            {
                ProgressText = p.Message + $"  ·  {p.Succeeded:N0} uploaded, {p.Failed:N0} failed";
                ProgressValue = p.Total == 0 ? 0 : 100.0 * p.Sent / p.Total;
            });
            var session = _session;
            await Task.Run(() => upload.SendAsync(company, session, progress, _cts.Token));
            ShowResults(session);
        }
        catch (Exception ex)
        {
            ShowBanner(ex.Message, BannerKind.Error);
        }
        finally
        {
            IsSending = false;
            ProgressText = null;
            _cts.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private void CancelUpload() => _cts?.Cancel();

    private void ShowResults(UploadSession s)
    {
        Records.Clear();
        foreach (var r in s.Records) Records.Add(r);
        ResultTotal = s.Total;
        ResultSuccess = s.SuccessCount;
        ResultFailed = s.FailedCount;
        ResultUnknown = s.UnknownCount;
        ResultPending = s.PendingCount;
        ResultSkipped = s.SkippedCount;
        ResultTime = (s.FinishedAt ?? DateTimeOffset.Now).LocalDateTime.ToString("dd MMM yyyy HH:mm:ss");
        ReadyCount = s.PendingCount;
        SafeRetryCount = s.Records.Count(r => r.CanRetrySafely);
        Step = UploadStep.Results;
        var kind = s.SuccessCount == s.Total - s.SkippedCount ? BannerKind.Success : s.SuccessCount == 0 ? BannerKind.Error : BannerKind.Warning;
        ShowBanner((s.TestMode ? "TEST upload finished: " : "Upload finished: ") +
                   $"{s.SuccessCount:N0} uploaded, {s.FailedCount:N0} rejected/invalid, {s.UnknownCount:N0} not confirmed, {s.PendingCount:N0} not sent" +
                   (s.Cancelled ? " (cancelled)" : "") + "." + (s.Warning is null ? "" : " " + s.Warning), kind);
    }

    [RelayCommand]
    private async Task RetrySafeAsync() => await RetryAsync(includeUnconfirmed: false);

    [RelayCommand]
    private async Task RetryUnconfirmedAsync()
    {
        if (!dialogs.Confirm("Resend unconfirmed records",
                "For 'Not confirmed' records the company may already have stored the data (for example the connection dropped after sending).\n\n" +
                "Only continue if you have checked with the company that these records were NOT received. Otherwise they could be duplicated.\n\nResend them now?",
                dangerous: true))
            return;
        await RetryAsync(includeUnconfirmed: true);
    }

    private async Task RetryAsync(bool includeUnconfirmed)
    {
        if (_session is null || SelectedCompany is null) return;
        var retry = await upload.PrepareRetryAsync(SelectedCompany, _session, includeUnconfirmed);
        if (retry.PendingCount == 0)
        {
            ShowBanner("No records can be retried. Rejected records usually need their data fixed in the file first.", BannerKind.Info);
            return;
        }
        _session = retry;
        _diamonds = retry.Records.Where(r => r.Diamond is not null).Select(r => r.Diamond!).ToList();
        Records.Clear();
        foreach (var r in retry.Records) Records.Add(r);
        ReadyCount = retry.PendingCount;
        InvalidCount = retry.Records.Count(r => r.Status == UploadRecordStatus.Invalid);
        await UploadAsync();
    }

    [RelayCommand]
    private async Task ExportReportAsync()
    {
        if (_session is null) return;
        var path = dialogs.SaveFile("Save upload report", "Excel workbook (*.xlsx)|*.xlsx",
            $"upload-{SelectedCompany?.Code}-{DateTime.Now:yyyyMMdd-HHmm}.xlsx", paths.ExportsDir);
        if (path is null) return;
        await RunBusyAsync("Saving report…", async () =>
        {
            await files.ExportUploadReportAsync(path, _session);
            ShowBanner($"Report saved to {path}", BannerKind.Success);
        });
    }
}
