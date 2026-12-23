using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Download;
using DiamondApiManager.Application.Testing;
using DiamondApiManager.Application.Upload;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.MockServer;

namespace DiamondApiManager.IntegrationTests;

/// <summary>Scenario 5: invalid credentials, expired token, network failure, malformed responses, timeouts.</summary>
public class ReliabilityTests(MockServerFixture mock) : IClassFixture<MockServerFixture>
{
    private static void AddScenario(ApiEndpointConfig cfg, string scenario) =>
        cfg.Headers.Add(new KeyValueItem("X-Mock-Scenario", scenario));

    [Fact]
    public async Task Invalid_api_key_is_reported_as_authentication_failure()
    {
        using var host = new AppHost();
        await host.SeedMockCompaniesAsync(mock.BaseUrl);
        host.Get<ISecretStore>().Set(SecretKeys.For(MockCompanies.CompanyBId, ApiDirection.Get, SecretKeys.ApiKey), "wrong-key-000");
        var b = await host.CompanyAsync(MockCompanies.CompanyBId);
        var r = await host.Get<DownloadService>().FetchAsync(b, new SearchCriteria(), 10, null, CancellationToken.None);
        Assert.False(r.Success);
        Assert.Equal(ApiErrorKind.Authentication, r.ErrorKind);
        Assert.Contains("rejected the credentials", r.Error);
        var history = await host.Get<IApiHistoryStore>().QueryAsync(new HistoryQuery { Category = HistoryCategory.Authentication });
        Assert.NotEmpty(history);
    }

    [Fact]
    public async Task Missing_credentials_are_explained_before_sending()
    {
        using var host = new AppHost();
        await host.SeedMockCompaniesAsync(mock.BaseUrl);
        host.Get<ISecretStore>().Set(SecretKeys.For(MockCompanies.CompanyAId, ApiDirection.Get, SecretKeys.BearerToken), null);
        var a = await host.CompanyAsync(MockCompanies.CompanyAId);
        var r = await host.Get<DownloadService>().FetchAsync(a, new SearchCriteria(), 10, null, CancellationToken.None);
        Assert.Contains("has not been entered", r.Error);
        var auth = await host.Get<ConnectionTestService>().TestAuthenticationAsync(a, ApiDirection.Get, CancellationToken.None);
        Assert.False(auth.Success);
    }

    [Fact]
    public async Task OAuth_token_is_cached_and_refreshed_after_expiry()
    {
        using var host = new AppHost();
        await host.SeedMockCompaniesAsync(mock.BaseUrl, companyAUsesOAuth: true);
        var a = await host.CompanyAsync(MockCompanies.CompanyAId);
        var download = host.Get<DownloadService>();
        var tokensBefore = mock.Server.State.TokenRequests;

        var r1 = await download.FetchAsync(a, new SearchCriteria(), 120, null, CancellationToken.None); // 3 pages
        Assert.True(r1.Success, r1.Error);
        Assert.Equal(1, mock.Server.State.TokenRequests - tokensBefore); // one token reused for all pages

        mock.Server.State.ExpireAllTokens(); // company invalidates the token early
        var r2 = await download.FetchAsync(a, new SearchCriteria(), 10, null, CancellationToken.None);
        Assert.True(r2.Success, r2.Error);
        Assert.Equal(2, mock.Server.State.TokenRequests - tokensBefore); // refreshed once, request then succeeded
    }

    [Fact]
    public async Task OAuth_token_is_not_used_after_its_secret_was_removed_or_replaced()
    {
        using var host = new AppHost();
        await host.SeedMockCompaniesAsync(mock.BaseUrl, companyAUsesOAuth: true);
        var a = await host.CompanyAsync(MockCompanies.CompanyAId);
        var download = host.Get<DownloadService>();
        Assert.True((await download.FetchAsync(a, new SearchCriteria(), 10, null, CancellationToken.None)).Success);

        // As after importing a configuration that points to another server: the token must not go there.
        var secret = SecretKeys.For(MockCompanies.CompanyAId, ApiDirection.Get, SecretKeys.ClientSecret);
        host.Get<ISecretStore>().Set(secret, null);
        var gets = mock.Server.State.GetRequests;
        var removed = await download.FetchAsync(a, new SearchCriteria(), 10, null, CancellationToken.None);
        Assert.False(removed.Success);
        Assert.Contains("has not been entered", removed.Error);
        Assert.Equal(gets, mock.Server.State.GetRequests);

        host.Get<ISecretStore>().Set(secret, "bad-secret-xyz");
        Assert.False((await download.FetchAsync(a, new SearchCriteria(), 10, null, CancellationToken.None)).Success);
        Assert.Equal(gets, mock.Server.State.GetRequests);
    }

    [Fact]
    public async Task Wrong_oauth_client_secret_fails_clearly()
    {
        using var host = new AppHost();
        await host.SeedMockCompaniesAsync(mock.BaseUrl, companyAUsesOAuth: true);
        host.Get<ISecretStore>().Set(SecretKeys.For(MockCompanies.CompanyAId, ApiDirection.Get, SecretKeys.ClientSecret), "bad-secret-xyz");
        var a = await host.CompanyAsync(MockCompanies.CompanyAId);
        var outcome = await host.Get<ConnectionTestService>().TestAuthenticationAsync(a, ApiDirection.Get, CancellationToken.None);
        Assert.False(outcome.Success);
        Assert.Contains("refused the client ID/secret", outcome.Message);
    }

    [Fact]
    public async Task Network_failure_is_reported_without_crashing()
    {
        using var host = new AppHost();
        var b = MockCompanies.CompanyB("http://127.0.0.1:1"); // nothing listens on port 1
        await host.Get<ICompanyRepository>().SaveAsync(b);
        foreach (var (k, v) in MockCompanies.Secrets()) host.Get<ISecretStore>().Set(k, v);
        var r = await host.Get<DownloadService>().FetchAsync(b, new SearchCriteria(), 10, null, CancellationToken.None);
        Assert.False(r.Success);
        Assert.Equal(ApiErrorKind.Network, r.ErrorKind);
        Assert.Contains("Could not connect", r.Error);
        var conn = await host.Get<ConnectionTestService>().TestConnectionAsync(b, ApiDirection.Get, CancellationToken.None);
        Assert.False(conn.Success);
    }

    [Theory]
    [InlineData("invalid-json", "not valid JSON")]
    [InlineData("server-error", "HTTP 500")]
    [InlineData("drop-connection", "Could not connect")]
    public async Task Malformed_and_failing_responses_on_get(string scenario, string expected)
    {
        using var host = new AppHost();
        await host.SeedMockCompaniesAsync(mock.BaseUrl);
        var a = await host.CompanyAsync(MockCompanies.CompanyAId);
        AddScenario(a.GetApi!, scenario);
        var r = await host.Get<DownloadService>().FetchAsync(a, new SearchCriteria(), 10, null, CancellationToken.None);
        Assert.False(r.Success);
        Assert.Contains(expected, r.Error);
    }

    [Fact]
    public async Task Get_timeout_is_reported_and_cancel_works()
    {
        using var host = new AppHost();
        await host.SeedMockCompaniesAsync(mock.BaseUrl);
        var a = await host.CompanyAsync(MockCompanies.CompanyAId);
        a.GetApi!.TimeoutSeconds = 1;
        AddScenario(a.GetApi, "timeout");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await host.Get<DownloadService>().FetchAsync(a, new SearchCriteria(), 10, null, CancellationToken.None);
        Assert.Equal(ApiErrorKind.Timeout, r.ErrorKind);
        Assert.Contains("did not respond in time", r.Error);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), "GET retries are bounded");

        a.GetApi.TimeoutSeconds = 60;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var cancelled = await host.Get<DownloadService>().FetchAsync(a, new SearchCriteria(), 10, null, cts.Token);
        Assert.True(cancelled.Cancelled);
    }

    [Fact]
    public async Task Post_timeout_and_server_error_are_unconfirmed_and_not_resent()
    {
        using var host = new AppHost();
        await host.SeedMockCompaniesAsync(mock.BaseUrl);
        var b = await host.CompanyAsync(MockCompanies.CompanyBId);
        b.PostApi!.TimeoutSeconds = 1;
        AddScenario(b.PostApi, "timeout");
        var upload = host.Get<UploadService>();
        var d = new Diamond { StockNumber = "TO-" + Guid.NewGuid().ToString("N")[..8], Carat = 1m, Shape = "Oval", Price = 1000m, Currency = "USD" };
        var before = mock.Server.State.PostRequests;
        var s = await upload.PrepareAsync(b, [d], new UploadOptions());
        await upload.SendAsync(b, s, null, CancellationToken.None);
        Assert.Equal(UploadRecordStatus.Unknown, s.Records[0].Status);
        Assert.False(s.Records[0].CanRetrySafely);              // Company B has no idempotency keys
        Assert.Equal(1, mock.Server.State.PostRequests - before); // never automatically resent
        var retry = await upload.PrepareRetryAsync(b, s, includeUnconfirmed: false);
        Assert.Empty(retry.Records);

        var a = await host.CompanyAsync(MockCompanies.CompanyAId);
        AddScenario(a.PostApi!, "server-error");
        var s2 = await upload.PrepareAsync(a, [new Diamond { StockNumber = "SE-1", Carat = 1m, Shape = "Round", Price = 10m }], new UploadOptions());
        await upload.SendAsync(a, s2, null, CancellationToken.None);
        Assert.Equal(UploadRecordStatus.Unknown, s2.Records[0].Status);
        Assert.True(s2.Records[0].CanRetrySafely); // Company A deduplicates with Idempotency-Key
    }

    [Fact]
    public async Task Post_validation_error_422_is_shown_per_record()
    {
        using var host = new AppHost();
        await host.SeedMockCompaniesAsync(mock.BaseUrl);
        var b = await host.CompanyAsync(MockCompanies.CompanyBId);
        var upload = host.Get<UploadService>();
        var s = await upload.PrepareAsync(b, [new Diamond { StockNumber = "V-" + Guid.NewGuid().ToString("N")[..6], Carat = 1m, Color = "Blue", Price = 100m }], new UploadOptions());
        await upload.SendAsync(b, s, null, CancellationToken.None);
        Assert.Equal(UploadRecordStatus.Failed, s.Records[0].Status);
        Assert.Equal(422, s.Records[0].HttpStatus);
        Assert.Contains("colour must be a single letter", s.Records[0].Message);
    }

    [Fact]
    public async Task Secrets_never_reach_disk_in_plain_text()
    {
        using var host = new AppHost(fileLogging: true);
        await host.SeedMockCompaniesAsync(mock.BaseUrl, companyAUsesOAuth: true);
        host.Get<ISecretStore>().Set(SecretKeys.For(MockCompanies.CompanyBId, ApiDirection.Get, SecretKeys.ApiKey), MockApiServer.CompanyBApiKey);
        var download = host.Get<DownloadService>();
        await download.FetchAsync(await host.CompanyAsync(MockCompanies.CompanyAId), new SearchCriteria(), 10, null, CancellationToken.None);
        await download.FetchAsync(await host.CompanyAsync(MockCompanies.CompanyBId), new SearchCriteria(), 10, null, CancellationToken.None);
        // Failure paths log too.
        host.Get<ISecretStore>().Set(SecretKeys.For(MockCompanies.CompanyBId, ApiDirection.Get, SecretKeys.ApiKey), "WRONG-key-but-still-secret");
        await download.FetchAsync(await host.CompanyAsync(MockCompanies.CompanyBId), new SearchCriteria(), 10, null, CancellationToken.None);
        await Serilog.Log.CloseAndFlushAsync();

        var text = host.AllDataText();
        Assert.Contains("X-API-KEY: ***", text); // the header was logged, masked
        foreach (var secret in new[] { MockApiServer.CompanyBApiKey, MockApiServer.CompanyAClientSecret, "WRONG-key-but-still-secret", "mock-a-oauth-" })
            Assert.DoesNotContain(secret, text);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(host.DataRoot, "Logs")));
    }
}
