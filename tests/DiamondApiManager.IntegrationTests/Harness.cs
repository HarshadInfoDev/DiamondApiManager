using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Infrastructure;
using DiamondApiManager.Infrastructure.Storage;
using DiamondApiManager.MockServer;
using Microsoft.Extensions.DependencyInjection;

namespace DiamondApiManager.IntegrationTests;

/// <summary>One mock server per test class.</summary>
public sealed class MockServerFixture : IAsyncLifetime
{
    public MockApiServer Server { get; private set; } = null!;
    public string BaseUrl => Server.BaseUrl;
    public async Task InitializeAsync() => Server = await MockApiServer.StartAsync();
    public async Task DisposeAsync() => await Server.DisposeAsync();
}

/// <summary>
/// The real application service graph (same registration the desktop app uses) on an isolated data folder,
/// with real DPAPI, real HttpClient and real file storage.
/// </summary>
public sealed class AppHost : IDisposable
{
    public string DataRoot { get; }
    public ServiceProvider Services { get; }
    private readonly bool _deleteOnDispose;

    public AppHost(string? dataRoot = null, bool fileLogging = false)
    {
        _deleteOnDispose = dataRoot is null;
        DataRoot = dataRoot ?? Path.Combine(Path.GetTempPath(), "dam-it", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(DataRoot);
        var services = new ServiceCollection();
        if (fileLogging) { paths.EnsureCreated(); services.AddDiamondLogging(paths); }
        else services.AddLogging();
        services.AddDiamondApiManager(paths);
        Services = services.BuildServiceProvider();
    }

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    /// <summary>Saves both mock companies and their credentials.</summary>
    public async Task SeedMockCompaniesAsync(string baseUrl, bool companyAUsesOAuth = false)
    {
        var repo = Get<ICompanyRepository>();
        await repo.SaveAsync(MockCompanies.CompanyA(baseUrl, companyAUsesOAuth));
        await repo.SaveAsync(MockCompanies.CompanyB(baseUrl));
        var secrets = Get<ISecretStore>();
        foreach (var (k, v) in MockCompanies.Secrets(companyAUsesOAuth)) secrets.Set(k, v);
    }

    public async Task<DiamondApiManager.Domain.Companies.Company> CompanyAsync(Guid id) =>
        (await Get<ICompanyRepository>().GetAsync(id))!;

    /// <summary>All text written under the data folder (to prove secrets never reach disk in plain text).</summary>
    public string AllDataText()
    {
        Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(); // ensure logging flushed via disposal elsewhere
        var sb = new System.Text.StringBuilder();
        foreach (var f in Directory.GetFiles(DataRoot, "*", SearchOption.AllDirectories))
        {
            if (f.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var r = new StreamReader(fs);
            sb.AppendLine(r.ReadToEnd());
        }
        return sb.ToString();
    }

    public void Dispose()
    {
        Services.Dispose();
        if (_deleteOnDispose)
            try { Directory.Delete(DataRoot, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
