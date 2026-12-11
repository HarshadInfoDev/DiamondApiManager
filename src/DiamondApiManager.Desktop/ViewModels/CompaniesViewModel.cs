using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Desktop.Services;
using DiamondApiManager.Domain.Companies;

namespace DiamondApiManager.Desktop.ViewModels;

public sealed class CompanyRow(Company c)
{
    public Company Company { get; } = c;
    public Guid Id => Company.Id;
    public string Name => Company.Name;
    public string Code => Company.Code;
    public string? Description => Company.Description;
    public bool IsActive => Company.IsActive;
    public bool IsFavorite => Company.IsFavorite;
    public string StatusText => Company.IsActive ? "Active" : "Inactive";
    public string Apis => (Company.HasGet, Company.HasPost) switch
    {
        (true, true) => "GET + POST",
        (true, false) => "GET only",
        (false, true) => "POST only",
        _ => "Not configured"
    };
    public string Created => Company.CreatedAt.LocalDateTime.ToString("dd MMM yyyy", CultureInfo.CurrentCulture);
    public string FavoriteGlyph => Company.IsFavorite ? "" : "";
}

public sealed partial class CompaniesViewModel(ICompanyRepository repo, ISecretStore secrets, IDialogService dialogs, AppState state) : PageViewModel
{
    public override string Title => "Companies";
    public override string Subtitle => "Partner companies you download diamonds from or upload diamonds to";

    private List<CompanyRow> _all = [];
    public ObservableCollection<CompanyRow> Rows { get; } = [];

    [ObservableProperty] private string? _search;
    [ObservableProperty] private CompanyRow? _selected;

    // ---- editor ----
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private bool _isNew;
    [ObservableProperty] private string _editName = string.Empty;
    [ObservableProperty] private string _editCode = string.Empty;
    [ObservableProperty] private string? _editDescription;
    [ObservableProperty] private string? _editContact;
    [ObservableProperty] private decimal? _editDefaultMarkup;
    [ObservableProperty] private string _editCurrency = "USD";
    [ObservableProperty] private bool _editActive = true;
    [ObservableProperty] private string? _editError;
    private Guid _editId;

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        await LoadAsync();
        if (parameter is "new") New();
        if (repo.RecoveryMessages.Count > 0)
            ShowBanner(string.Join(" ", repo.RecoveryMessages), BannerKind.Warning);
    }

    private async Task LoadAsync()
    {
        _all = (await repo.GetAllAsync()).Select(c => new CompanyRow(c)).ToList();
        ApplyFilter();
    }

    partial void OnSearchChanged(string? value) => ApplyFilter();

    private void ApplyFilter()
    {
        var keep = Selected?.Id;
        Rows.Clear();
        var q = Search?.Trim();
        foreach (var r in _all.Where(r => string.IsNullOrEmpty(q)
                     || r.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                     || r.Code.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                     || (r.Description?.Contains(q, StringComparison.CurrentCultureIgnoreCase) ?? false)))
            Rows.Add(r);
        Selected = Rows.FirstOrDefault(r => r.Id == keep);
    }

    partial void OnSelectedChanged(CompanyRow? value)
    {
        if (value is not null && !IsNew) BeginEdit(value.Company);
        else if (value is null && !IsNew) IsEditing = false;
    }

    [RelayCommand]
    private void New()
    {
        Selected = null;
        IsNew = true;
        _editId = Guid.NewGuid();
        EditName = string.Empty;
        EditCode = string.Empty;
        EditDescription = null;
        EditContact = null;
        EditDefaultMarkup = null;
        EditCurrency = "USD";
        EditActive = true;
        EditError = null;
        IsEditing = true;
    }

    private void BeginEdit(Company c)
    {
        IsNew = false;
        _editId = c.Id;
        EditName = c.Name;
        EditCode = c.Code;
        EditDescription = c.Description;
        EditContact = c.ContactInfo;
        EditDefaultMarkup = c.DefaultMarkupPercent;
        EditCurrency = c.DefaultCurrency;
        EditActive = c.IsActive;
        EditError = null;
        IsEditing = true;
    }

    [RelayCommand]
    private void CancelEdit()
    {
        IsNew = false;
        IsEditing = false;
        Selected = null;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var company = (await repo.GetAsync(_editId)) ?? new Company { Id = _editId, CreatedAt = DateTimeOffset.Now };
        company.Name = EditName.Trim();
        company.Code = EditCode.Trim().ToUpperInvariant();
        company.Description = string.IsNullOrWhiteSpace(EditDescription) ? null : EditDescription.Trim();
        company.ContactInfo = string.IsNullOrWhiteSpace(EditContact) ? null : EditContact.Trim();
        company.DefaultMarkupPercent = EditDefaultMarkup;
        company.DefaultCurrency = string.IsNullOrWhiteSpace(EditCurrency) ? "USD" : EditCurrency.Trim().ToUpperInvariant();
        company.IsActive = EditActive;
        try
        {
            await repo.SaveAsync(company);
        }
        catch (InvalidOperationException ex)
        {
            EditError = ex.Message;
            return;
        }
        var wasNew = IsNew;
        IsNew = false;
        await LoadAsync();
        Selected = Rows.FirstOrDefault(r => r.Id == company.Id);
        state.NotifyCompaniesChanged();
        ShowBanner(wasNew
            ? $"'{company.Name}' was added. Next step: set up its download and/or upload API in API Configuration."
            : $"'{company.Name}' was saved.", BannerKind.Success);
    }

    [RelayCommand]
    private async Task DeleteAsync(CompanyRow? row)
    {
        row ??= Selected;
        if (row is null) return;
        if (!dialogs.Confirm("Delete company",
                $"Delete '{row.Name}'?\n\nIts API configuration, field mapping and stored credentials will be removed. " +
                "A copy of the configuration (without credentials) is kept in the Companies\\Deleted folder.", dangerous: true))
            return;
        await repo.DeleteAsync(row.Id);
        secrets.RemoveAllForCompany(row.Id);
        IsEditing = false;
        Selected = null;
        await LoadAsync();
        state.NotifyCompaniesChanged();
        ShowBanner($"'{row.Name}' was deleted.", BannerKind.Success);
    }

    [RelayCommand]
    private async Task ToggleActiveAsync(CompanyRow? row)
    {
        row ??= Selected;
        if (row is null) return;
        var c = row.Company;
        c.IsActive = !c.IsActive;
        await repo.SaveAsync(c);
        await LoadAsync();
        state.NotifyCompaniesChanged();
        ShowBanner($"'{c.Name}' is now {(c.IsActive ? "active" : "inactive")}.", BannerKind.Info);
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync(CompanyRow? row)
    {
        if (row is null) return;
        row.Company.IsFavorite = !row.Company.IsFavorite;
        await repo.SaveAsync(row.Company);
        await LoadAsync();
        state.NotifyCompaniesChanged();
    }

    [RelayCommand] private void ConfigureApi(CompanyRow? row) => Shell.Navigate("api", (row ?? Selected)?.Id);
    [RelayCommand] private void EditMapping(CompanyRow? row) => Shell.Navigate("mapping", (row ?? Selected)?.Id);
    [RelayCommand] private void ViewHistory(CompanyRow? row) => Shell.Navigate("history", (row ?? Selected)?.Id);
}
