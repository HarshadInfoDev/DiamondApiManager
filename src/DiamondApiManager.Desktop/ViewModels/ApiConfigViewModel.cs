using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Testing;
using DiamondApiManager.Desktop.Services;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Infrastructure.Http;

namespace DiamondApiManager.Desktop.ViewModels;

public sealed partial class ApiConfigViewModel(
    ICompanyRepository repo, ISecretStore secrets, ConnectionTestService tests, IDialogService dialogs, AppState state) : PageViewModel
{
    public override string Title => "API Configuration";
    public override string Subtitle => "How this application talks to each company's download (GET) and upload (POST) API";

    public ObservableCollection<Company> Companies { get; } = [];
    [ObservableProperty] private Company? _selectedCompany;
    [ObservableProperty] private EndpointEditor? _get;
    [ObservableProperty] private EndpointEditor? _post;
    [ObservableProperty] private int _selectedTab;

    [ObservableProperty] private string? _testTitle;
    [ObservableProperty] private string? _testMessage;
    [ObservableProperty] private bool? _testSuccess;
    [ObservableProperty] private string? _testDetails;
    [ObservableProperty] private bool _isTesting;
    public ObservableCollection<Diamond> TestSample { get; } = [];

    private CancellationTokenSource? _testCts;

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        var keep = parameter as Guid? ?? SelectedCompany?.Id;
        Companies.Clear();
        foreach (var c in await repo.GetAllAsync()) Companies.Add(c);
        SelectedCompany = Companies.FirstOrDefault(c => c.Id == keep) ?? Companies.FirstOrDefault();
        if (parameter is Guid) SelectedTab = 0;
    }

    partial void OnSelectedCompanyChanged(Company? value)
    {
        ClearTest();
        if (value is null)
        {
            Get = Post = null;
            return;
        }
        Get = new EndpointEditor(ApiDirection.Get, value.Id, value.GetApi, secrets);
        Post = new EndpointEditor(ApiDirection.Post, value.Id, value.PostApi, secrets);
    }

    [RelayCommand]
    private Task SaveAsync() => SaveCoreAsync();

    private async Task<bool> SaveCoreAsync()
    {
        if (SelectedCompany is null || Get is null || Post is null) return false;
        var errors = Get.Apply().Select(e => "Download (GET): " + e).Concat(Post.Apply().Select(e => "Upload (POST): " + e)).ToList();
        if (errors.Count > 0)
        {
            ShowBanner(string.Join(Environment.NewLine, errors), BannerKind.Error);
            return false;
        }

        if (!ConfirmInsecureHttp()) return false;

        var company = await repo.GetAsync(SelectedCompany.Id) ?? SelectedCompany;
        // Preserve mappings edited on the Field Mapping page since this editor was opened.
        var getMapping = company.GetApi?.Mapping;
        var postMapping = company.PostApi?.Mapping;
        company.GetApi = Get.Enabled ? Get.Config : null;
        company.PostApi = Post.Enabled ? Post.Config : null;
        if (company.GetApi is not null && getMapping is not null) company.GetApi.Mapping = getMapping;
        if (company.PostApi is not null && postMapping is not null) company.PostApi.Mapping = postMapping;

        try
        {
            await repo.SaveAsync(company);
        }
        catch (InvalidOperationException ex)
        {
            ShowBanner(ex.Message, BannerKind.Error);
            return false;
        }
        Get.PersistSecrets();
        Post.PersistSecrets();
        state.NotifyCompaniesChanged();

        var idx = Companies.IndexOf(SelectedCompany);
        var reloaded = await repo.GetAsync(company.Id);
        if (idx >= 0 && reloaded is not null)
        {
            Companies[idx] = reloaded;
            SelectedCompany = reloaded;
        }
        ShowBanner($"API configuration for '{company.Name}' saved. Credentials are stored encrypted for your Windows account.", BannerKind.Success);
        return true;
    }

    /// <summary>Asks once per server before credentials may be sent over http://.</summary>
    private bool ConfirmInsecureHttp()
    {
        var open = new[] { Get, Post }.OfType<EndpointEditor>().Where(e => e.Enabled)
            .Select(e => (e.Config, Servers: InsecureHttp.UnconfirmedServers(e.Config))).Where(x => x.Servers.Count > 0).ToList();
        if (open.Count == 0) return true;
        if (!dialogs.Confirm("Connection is not encrypted",
                $"{string.Join(", ", open.SelectMany(x => x.Servers).Distinct())} uses http:// instead of https://.\n\n" +
                "Your credentials and diamond data would travel unencrypted and could be read by others on the way. " +
                "Ask the company for an https:// address.\n\nSend credentials to this server anyway?", dangerous: true))
        {
            ShowBanner("Not saved. Enter an https:// address, or save again and allow the unencrypted connection.", BannerKind.Warning);
            return false;
        }
        foreach (var (config, servers) in open) config.InsecureHttpAllowedFor.AddRange(servers);
        return true;
    }

    [RelayCommand]
    private void CopyGetAuthToPost()
    {
        if (Get is null || Post is null) return;
        Post.CopyAuthFrom(Get);
        ShowBanner("Authentication copied from the download API. Click Save to keep it.", BannerKind.Info);
    }

    // ------------------------------------------------------------------ tests (always on the saved configuration)

    [RelayCommand] private Task TestGetConnectionAsync() => RunTestAsync("Test connection (download API)", (c, ct) => tests.TestConnectionAsync(c, ApiDirection.Get, ct));
    [RelayCommand] private Task TestPostConnectionAsync() => RunTestAsync("Test connection (upload API)", (c, ct) => tests.TestConnectionAsync(c, ApiDirection.Post, ct));
    [RelayCommand] private Task TestGetAuthAsync() => RunTestAsync("Test authentication (download API)", (c, ct) => tests.TestAuthenticationAsync(c, ApiDirection.Get, ct));
    [RelayCommand] private Task TestPostAuthAsync() => RunTestAsync("Test authentication (upload API)", (c, ct) => tests.TestAuthenticationAsync(c, ApiDirection.Post, ct));
    [RelayCommand] private Task TestGetApiAsync() => RunTestAsync("Test download (GET) – first 5 diamonds", (c, ct) => tests.TestGetAsync(c, ct));
    [RelayCommand] private Task TestPostApiAsync() => RunTestAsync("Test upload (POST) in test mode", (c, ct) => tests.TestPostAsync(c, ConnectionTestService.SampleDiamond(), ct));

    [RelayCommand]
    private void CancelTest() => _testCts?.Cancel();

    private async Task RunTestAsync(string title, Func<Company, CancellationToken, Task<TestOutcome>> test)
    {
        if (IsTesting || !await SaveCoreAsync()) return;
        var company = SelectedCompany!;
        ClearTest();
        TestTitle = title;
        TestMessage = "Running…";
        _testCts = new CancellationTokenSource();
        IsTesting = true;
        try
        {
            var outcome = await test(company, _testCts.Token);
            TestSuccess = outcome.Success;
            TestMessage = outcome.Message;
            TestDetails = outcome.Details;
            foreach (var d in outcome.Sample ?? []) TestSample.Add(d);
        }
        catch (OperationCanceledException)
        {
            TestSuccess = false;
            TestMessage = "Test cancelled.";
        }
        catch (Exception ex)
        {
            TestSuccess = false;
            TestMessage = ex.Message;
        }
        finally
        {
            IsTesting = false;
            _testCts.Dispose();
            _testCts = null;
        }
    }

    private void ClearTest()
    {
        TestTitle = null;
        TestMessage = null;
        TestSuccess = null;
        TestDetails = null;
        TestSample.Clear();
    }

    [RelayCommand] private void OpenMapping() => Shell.Navigate("mapping", SelectedCompany?.Id);
}
