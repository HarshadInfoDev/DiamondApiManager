using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Download;
using DiamondApiManager.Application.Files;
using DiamondApiManager.Desktop.Services;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Pricing;

namespace DiamondApiManager.Desktop.ViewModels;

public sealed partial class DownloadViewModel(
    ICompanyRepository repo, DownloadService download, DiamondFileService files, ISettingsStore settings,
    IDialogService dialogs, IAppPaths paths, AppState state) : PageViewModel
{
    public override string Title => "Download Diamonds";
    public override string Subtitle => "Fetch inventory from a company, review it, apply your markup and export";

    public ObservableCollection<Company> Companies { get; } = [];
    [ObservableProperty] private Company? _selectedCompany;
    [ObservableProperty] private SearchCriteria _criteria = new();
    [ObservableProperty] private int _maxCount = 500;
    [ObservableProperty] private bool _isFetching;
    [ObservableProperty] private string? _progressText;
    [ObservableProperty] private string? _supportedFiltersText;

    // ---- results grid with search, sort and paging ----
    private List<Diamond> _all = [];
    private List<Diamond> _filtered = [];
    public ObservableCollection<Diamond> PageItems { get; } = [];
    [ObservableProperty] private string? _gridSearch;
    [ObservableProperty] private bool _showInvalidOnly;
    [ObservableProperty] private int _pageIndex;
    [ObservableProperty] private int _pageSize = 100;
    public int[] PageSizes { get; } = [50, 100, 250, 500, 1000];
    [ObservableProperty] private string _pageText = "";
    [ObservableProperty] private string _resultSummary = "";
    [ObservableProperty] private bool _hasResults;
    [ObservableProperty] private IList<object>? _selectedItems;
    private string? _sortField;
    private ListSortDirection _sortDirection;

    // ---- margin ----
    [ObservableProperty] private decimal? _commonMarkup;
    [ObservableProperty] private decimal? _fixedAdjustment;
    [ObservableProperty] private decimal? _targetMargin;
    [ObservableProperty] private bool _overwriteIndividual;
    [ObservableProperty] private bool _applyToSelectedOnly;
    [ObservableProperty] private string _pricingSummary = "";

    // ---- saved searches ----
    public ObservableCollection<SavedSearch> SavedSearches { get; } = [];
    [ObservableProperty] private SavedSearch? _selectedSavedSearch;
    [ObservableProperty] private string? _newSearchName;

    private CancellationTokenSource? _cts;

    public string MarkupExplanation =>
        "Markup % is added on top of the supplier's price: 1,000 + 5% markup = 1,050. " +
        "Profit margin % is the profit as a share of YOUR selling price: 50 / 1,050 = 4.76%. " +
        "Markup is always calculated from the original price, so applying it again never adds it twice.";

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        var keep = parameter as Guid? ?? SelectedCompany?.Id;
        Companies.Clear();
        foreach (var c in (await repo.GetAllAsync()).Where(c => c.IsActive && c.HasGet)) Companies.Add(c);
        SelectedCompany = Companies.FirstOrDefault(c => c.Id == keep) ?? Companies.FirstOrDefault();
        CommonMarkup ??= settings.Current.LastCommonMarkupPercent;
        SavedSearches.Clear();
        foreach (var s in settings.Current.SavedSearches) SavedSearches.Add(s);
        if (Companies.Count == 0)
            ShowBanner("No active company has a download (GET) API yet. Add one in Companies and API Configuration.", BannerKind.Info);
    }

    partial void OnSelectedCompanyChanged(Company? value)
    {
        if (value?.GetApi is null) { SupportedFiltersText = null; return; }
        var supported = value.GetApi.Filters.Select(f => DownloadService.FilterLabel(f.Filter)).ToList();
        SupportedFiltersText = supported.Count == 0
            ? $"{value.Name} does not accept search filters; any filters you enter are applied on this computer after download."
            : $"{value.Name} filters on: {string.Join(", ", supported)}. Other filters are applied on this computer after download.";
    }

    // ------------------------------------------------------------------ fetch

    [RelayCommand]
    private async Task FetchAsync()
    {
        if (SelectedCompany is null) { ShowBanner("Choose a company first.", BannerKind.Warning); return; }
        if (IsFetching) return; // prevents accidental double fetch
        if (Criteria.CaratMin > Criteria.CaratMax || Criteria.PriceMin > Criteria.PriceMax)
        {
            ShowBanner("The 'from' value must not be larger than the 'to' value.", BannerKind.Warning);
            return;
        }
        if (_all.Any(d => d.HasPricingApplied) && !dialogs.Confirm("Replace results",
                "The current results have prices you adjusted. Fetching again replaces them. Continue?"))
            return;

        IsFetching = true;
        BannerText = null;
        ProgressText = "Connecting…";
        _cts = new CancellationTokenSource();
        var company = SelectedCompany;
        try
        {
            var progress = new Progress<DownloadProgress>(p => ProgressText = p.Message);
            var result = await Task.Run(() => download.FetchAsync(company, Criteria.Clone(), Math.Max(1, MaxCount), progress, _cts.Token));
            SetResults(result.Diamonds);
            state.DownloadedDiamonds = result.Diamonds;
            state.DownloadedFrom = company.Name;

            if (result.Cancelled)
                ShowBanner($"Download cancelled. {result.Diamonds.Count:N0} diamonds received before cancelling are shown.", BannerKind.Warning);
            else if (result.Error is not null)
                ShowBanner(result.Error + (result.Diamonds.Count > 0 ? $" ({result.Diamonds.Count:N0} diamonds received before the error are shown.)" : ""), BannerKind.Error);
            else
            {
                var msg = $"Downloaded {result.Diamonds.Count:N0} diamonds from {company.Name} in {result.Duration.TotalSeconds:0.0} s.";
                if (result.InvalidCount > 0) msg += $" {result.InvalidCount:N0} have data problems (highlighted) – see the 'Problems' column.";
                if (result.Warnings.Count > 0) msg += " " + string.Join(" ", result.Warnings);
                if (company.DefaultMarkupPercent is { } m) msg += $" The company's default markup of {m}% was applied.";
                ShowBanner(msg, result.InvalidCount > 0 || result.Warnings.Count > 0 ? BannerKind.Warning : BannerKind.Success);
            }
        }
        catch (Exception ex)
        {
            ShowBanner(ex.Message, BannerKind.Error);
        }
        finally
        {
            IsFetching = false;
            ProgressText = null;
            _cts.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    [RelayCommand]
    private void ClearFilters() => Criteria = new SearchCriteria();

    private void SetResults(List<Diamond> diamonds)
    {
        _all = diamonds;
        PageIndex = 0;
        ApplyGridFilter();
    }

    // ------------------------------------------------------------------ grid: search / sort / paging

    partial void OnGridSearchChanged(string? value) { PageIndex = 0; ApplyGridFilter(); }
    partial void OnShowInvalidOnlyChanged(bool value) { PageIndex = 0; ApplyGridFilter(); }
    partial void OnPageSizeChanged(int value) { PageIndex = 0; ShowPage(); }

    private void ApplyGridFilter()
    {
        var q = GridSearch?.Trim();
        IEnumerable<Diamond> items = _all;
        if (ShowInvalidOnly) items = items.Where(d => !d.IsValid);
        if (!string.IsNullOrEmpty(q))
            items = items.Where(d =>
                Contains(d.StockNumber, q) || Contains(d.DiamondCode, q) || Contains(d.CertificateNumber, q) ||
                Contains(d.Shape, q) || Contains(d.Color, q) || Contains(d.Clarity, q) || Contains(d.Lab, q));
        _filtered = Sort(items).ToList();
        ShowPage();
    }

    private static bool Contains(string? s, string q) => s?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false;

    private IEnumerable<Diamond> Sort(IEnumerable<Diamond> items)
    {
        if (_sortField is null) return items;
        Func<Diamond, object?> key = d => d.GetValue(_sortField) ?? (_sortField switch
        {
            nameof(Diamond.MarkupPercent) => d.MarkupPercent,
            nameof(Diamond.ProfitMarginPercent) => d.ProfitMarginPercent,
            _ => null
        });
        return _sortDirection == ListSortDirection.Ascending ? items.OrderBy(key, NullsLast.Instance) : items.OrderByDescending(key, NullsLast.Instance);
    }

    /// <summary>Called by the view when a column header is clicked: sorts ALL results, not just the visible page.</summary>
    public ListSortDirection SortBy(string field)
    {
        _sortDirection = _sortField == field && _sortDirection == ListSortDirection.Ascending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        _sortField = field;
        ApplyGridFilter();
        return _sortDirection;
    }

    private void ShowPage()
    {
        var pages = Math.Max(1, (int)Math.Ceiling(_filtered.Count / (double)PageSize));
        if (PageIndex >= pages) PageIndex = pages - 1;
        PageItems.Clear();
        foreach (var d in _filtered.Skip(PageIndex * PageSize).Take(PageSize)) PageItems.Add(d);
        PageText = _filtered.Count == 0 ? "No rows" : $"Rows {PageIndex * PageSize + 1:N0}–{Math.Min(_filtered.Count, (PageIndex + 1) * PageSize):N0} of {_filtered.Count:N0} · page {PageIndex + 1} of {pages}";
        HasResults = _all.Count > 0;
        var invalid = _all.Count(d => !d.IsValid);
        ResultSummary = _all.Count == 0 ? "" : $"{_all.Count:N0} diamonds · {invalid:N0} with problems";
        UpdatePricingSummary();
        PrevPageCommand.NotifyCanExecuteChanged();
        NextPageCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanPrev))] private void PrevPage() { PageIndex--; ShowPage(); }
    [RelayCommand(CanExecute = nameof(CanNext))] private void NextPage() { PageIndex++; ShowPage(); }
    private bool CanPrev() => PageIndex > 0;
    private bool CanNext() => (PageIndex + 1) * PageSize < _filtered.Count;

    // ------------------------------------------------------------------ margin

    private IEnumerable<Diamond> PricingTargets() =>
        ApplyToSelectedOnly && SelectedItems is { Count: > 0 } sel ? sel.OfType<Diamond>() : _all;

    [RelayCommand]
    private async Task ApplyMarkupAsync()
    {
        if (CommonMarkup is null) { ShowBanner("Enter a markup percentage first (for example 5).", BannerKind.Warning); return; }
        if (CommonMarkup is < -100 or > 1000) { ShowBanner("Markup must be between -100% and 1000%.", BannerKind.Warning); return; }
        var targets = PricingTargets().ToList();
        var skipped = targets.Count(d => !d.ApplyMarkup(CommonMarkup, MarkupSource.Common, OverwriteIndividual));
        UpdatePricingSummary();
        var s = settings.Current;
        s.LastCommonMarkupPercent = CommonMarkup;
        await settings.SaveAsync(s);
        ShowBanner($"{CommonMarkup}% markup applied to {targets.Count - skipped:N0} diamonds" +
                   (skipped > 0 ? $"; {skipped:N0} with an individual markup were left unchanged (tick 'Also replace individual markups' to change them)." : "."), BannerKind.Success);
    }

    [RelayCommand]
    private void ApplyFixedAdjustment()
    {
        var targets = PricingTargets().ToList();
        foreach (var d in targets) d.SetFixedAdjustment(FixedAdjustment);
        UpdatePricingSummary();
        ShowBanner(FixedAdjustment is null or 0 ? "Fixed adjustment removed." : $"Fixed adjustment of {FixedAdjustment:N2} applied to {targets.Count:N0} diamonds.", BannerKind.Success);
    }

    [RelayCommand]
    private void UseTargetMargin()
    {
        if (TargetMargin is null or >= 100 or < 0) { ShowBanner("Enter a target profit margin between 0 and 99.", BannerKind.Warning); return; }
        CommonMarkup = Math.Round(MarginCalculator.MarkupForTargetMargin(TargetMargin.Value), 2);
        ShowBanner($"A {TargetMargin}% profit margin needs a markup of {CommonMarkup}%. Click 'Apply markup' to use it.", BannerKind.Info);
    }

    [RelayCommand]
    private void ApplyCompanyDefault()
    {
        if (SelectedCompany?.DefaultMarkupPercent is not { } m) { ShowBanner("This company has no default markup. Set one in Companies.", BannerKind.Info); return; }
        foreach (var d in PricingTargets()) d.ApplyMarkup(m, MarkupSource.CompanyDefault, OverwriteIndividual);
        UpdatePricingSummary();
        ShowBanner($"Company default markup of {m}% applied.", BannerKind.Success);
    }

    [RelayCommand]
    private void ResetPrices()
    {
        var targets = PricingTargets().ToList();
        if (targets.Count == 0) return;
        if (!dialogs.Confirm("Reset prices", $"Remove all markups, adjustments and manual prices from {targets.Count:N0} diamonds? Final prices return to the original prices.")) return;
        foreach (var d in targets) d.ResetPricing();
        UpdatePricingSummary();
        ShowBanner("Prices reset to the original prices.", BannerKind.Success);
    }

    /// <summary>Called by the grid after the user edits a diamond's markup % or final price cell.</summary>
    public void OnRowPricingEdited(Diamond d, string column, string? text)
    {
        decimal? value = null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            if (!Application.Mapping.ValueConverter.TryParseDecimal(text, out var v)) { ShowBanner($"'{text}' is not a number.", BannerKind.Warning); return; }
            value = v;
        }
        try
        {
            if (column == "markup") d.ApplyMarkup(value, value.HasValue ? MarkupSource.Individual : MarkupSource.None, overwriteIndividual: true);
            else d.SetManualFinalPrice(value);
        }
        catch (ArgumentOutOfRangeException ex) { ShowBanner(ex.Message, BannerKind.Warning); }
        UpdatePricingSummary();
    }

    private void UpdatePricingSummary()
    {
        var withPrice = _all.Where(d => d.Price.HasValue).ToList();
        if (withPrice.Count == 0) { PricingSummary = ""; return; }
        var orig = withPrice.Sum(d => d.Price!.Value);
        var fin = withPrice.Sum(d => d.FinalPrice ?? d.Price!.Value);
        var currencies = withPrice.Select(d => d.Currency ?? "").Distinct().ToList();
        var cur = currencies.Count == 1 ? currencies[0] + " " : "";
        var margin = MarginCalculator.ProfitMarginPercent(orig, fin);
        PricingSummary = $"Before: {cur}{orig:N2}   →   After: {cur}{fin:N2}   (difference {cur}{fin - orig:N2}, profit margin {margin:0.##}%)" +
                         (currencies.Count > 1 ? "  · note: several currencies – totals are indicative only" : "");
    }

    // ------------------------------------------------------------------ export / hand-off

    [RelayCommand]
    private async Task ExportAsync(string? format)
    {
        if (_all.Count == 0) return;
        var ext = format == "csv" ? "csv" : "xlsx";
        var name = $"{SelectedCompany?.Code ?? "diamonds"}-{DateTime.Now:yyyyMMdd-HHmm}.{ext}";
        var path = dialogs.SaveFile("Export diamonds", ext == "csv" ? "CSV file (*.csv)|*.csv" : "Excel workbook (*.xlsx)|*.xlsx", name,
            settings.Current.LastExportFolder ?? paths.ExportsDir);
        if (path is null) return;
        await RunBusyAsync("Exporting…", async () =>
        {
            await files.ExportDiamondsAsync(path, _filtered.Count > 0 ? _filtered : _all);
            var s = settings.Current;
            s.LastExportFolder = Path.GetDirectoryName(path);
            await settings.SaveAsync(s);
            ShowBanner($"Exported {(_filtered.Count > 0 ? _filtered.Count : _all.Count):N0} diamonds to {path}", BannerKind.Success);
        });
    }

    [RelayCommand]
    private void SendToUpload()
    {
        if (_all.Count == 0) return;
        state.DownloadedDiamonds = _all;
        Shell.Navigate("upload", "downloaded");
    }

    // ------------------------------------------------------------------ saved searches

    [RelayCommand]
    private async Task SaveSearchAsync()
    {
        if (string.IsNullOrWhiteSpace(NewSearchName)) { ShowBanner("Type a name for the search first.", BannerKind.Warning); return; }
        var s = settings.Current;
        s.SavedSearches.RemoveAll(x => string.Equals(x.Name, NewSearchName.Trim(), StringComparison.OrdinalIgnoreCase));
        s.SavedSearches.Add(new SavedSearch { Name = NewSearchName.Trim(), CompanyId = SelectedCompany?.Id, Criteria = Criteria.Clone() });
        await settings.SaveAsync(s);
        SavedSearches.Clear();
        foreach (var x in s.SavedSearches) SavedSearches.Add(x);
        ShowBanner($"Search '{NewSearchName.Trim()}' saved.", BannerKind.Success);
        NewSearchName = null;
    }

    partial void OnSelectedSavedSearchChanged(SavedSearch? value)
    {
        if (value is null) return;
        Criteria = value.Criteria.Clone();
        if (value.CompanyId is { } id && Companies.FirstOrDefault(c => c.Id == id) is { } c) SelectedCompany = c;
    }

    [RelayCommand]
    private async Task DeleteSearchAsync()
    {
        if (SelectedSavedSearch is null) return;
        var s = settings.Current;
        s.SavedSearches.RemoveAll(x => x.Name == SelectedSavedSearch.Name);
        await settings.SaveAsync(s);
        SavedSearches.Remove(SelectedSavedSearch);
        SelectedSavedSearch = null;
    }

    private sealed class NullsLast : IComparer<object?>
    {
        public static readonly NullsLast Instance = new();
        public int Compare(object? x, object? y) => (x, y) switch
        {
            (null, null) => 0,
            (null, _) => 1,
            (_, null) => -1,
            (decimal a, decimal b) => a.CompareTo(b),
            _ => string.Compare(x.ToString(), y.ToString(), StringComparison.OrdinalIgnoreCase)
        };
    }
}
