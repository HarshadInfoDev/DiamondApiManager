using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Common;
using DiamondApiManager.Application.Download;
using DiamondApiManager.Application.Upload;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;

namespace DiamondApiManager.Application.Testing;

public sealed record TestOutcome(bool Success, string Message, string? Details = null, IReadOnlyList<Diamond>? Sample = null);

/// <summary>Connection, authentication, GET and POST tests. A POST test never sends live data.</summary>
public sealed class ConnectionTestService(IApiClient api, DownloadService download, UploadService upload)
{
    public async Task<TestOutcome> TestConnectionAsync(Company company, ApiDirection direction, CancellationToken ct)
    {
        var cfg = direction == ApiDirection.Get ? company.GetApi : company.PostApi;
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.EndpointUrl)) return new(false, "No endpoint URL is configured.");
        if (!Uri.TryCreate(cfg.EndpointUrl, UriKind.Absolute, out var uri)) return new(false, "The endpoint URL is not a valid web address.");

        // Reachability only: plain GET to the endpoint without credentials and without a body.
        var response = await api.SendAsync(new ApiCallContext(company, direction, HistoryCategory.ConnectionTest), cfg,
            new ApiRequest { Method = HttpMethod.Get, Url = cfg.EndpointUrl, SkipAuthentication = true }, ct).ConfigureAwait(false);
        if (response.ResponseReceived)
            return new(true, $"Server {uri.Host} is reachable (answered HTTP {response.StatusCode} in {response.Duration.TotalMilliseconds:N0} ms).");
        return new(false, DownloadService.Describe(company, response));
    }

    public async Task<TestOutcome> TestAuthenticationAsync(Company company, ApiDirection direction, CancellationToken ct)
    {
        var cfg = direction == ApiDirection.Get ? company.GetApi : company.PostApi;
        if (cfg is null) return new(false, "This API is not configured.");
        var (ok, message) = await api.TestAuthenticationAsync(new ApiCallContext(company, direction, HistoryCategory.Authentication), cfg, ct).ConfigureAwait(false);
        if (!ok || direction == ApiDirection.Post || cfg.Auth.Type is AuthType.None or AuthType.OAuth2ClientCredentials)
            return new(ok, message);

        // For static credentials on a GET endpoint, prove them with a real (read-only) request.
        var get = await TestGetAsync(company, ct).ConfigureAwait(false);
        return get.Success
            ? new(true, "Credentials accepted by the company.")
            : new(false, get.Message);
    }

    public async Task<TestOutcome> TestGetAsync(Company company, CancellationToken ct)
    {
        var result = await download.FetchAsync(company, new SearchCriteria(), 5, null, ct, applyCompanyDefaultMarkup: false).ConfigureAwait(false);
        if (!result.Success)
            return new(false, result.Error ?? "The request did not complete.");
        var invalid = result.InvalidCount;
        var msg = result.Diamonds.Count == 0
            ? "The API answered, but returned no diamonds. Check 'Records path' and the mapping."
            : $"Received {result.Diamonds.Count} sample diamond(s)." + (invalid > 0 ? $" {invalid} have mapping/validation problems – review the Field Mapping." : " Mapping looks good.");
        return new(result.Diamonds.Count > 0 && invalid == 0, msg, string.Join(Environment.NewLine, result.Warnings), result.Diamonds);
    }

    /// <summary>Sends one record using the company's explicit test mode. Refused when no test mode is configured.</summary>
    public async Task<TestOutcome> TestPostAsync(Company company, Diamond sample, CancellationToken ct)
    {
        var cfg = company.PostApi;
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.EndpointUrl)) return new(false, "No upload (POST) API is configured.");
        if (!cfg.Payload.HasTestMode)
            return new(false, "A test upload is not allowed: no test mode is configured for this company (test URL, test header or test query parameter). " +
                              "This protects you from creating real inventory during a test.");

        var session = await upload.PrepareAsync(company, [sample], new UploadOptions { TestMode = true, SourceFile = "Connection test" }, ct).ConfigureAwait(false);
        var rec = session.Records[0];
        if (rec.Status != UploadRecordStatus.Pending)
            return new(false, $"The sample record could not be prepared: {rec.Message}", rec.PayloadJson);
        var body = upload.BuildRequestBodies(company, session).FirstOrDefault();
        await upload.SendAsync(company, session, null, ct).ConfigureAwait(false);
        return rec.Status == UploadRecordStatus.Success
            ? new(true, "Test upload accepted by the company in test mode. No live inventory was created.", JsonDefaults.TryPretty(body))
            : new(false, $"Test upload not accepted: {rec.Message}", JsonDefaults.TryPretty(body));
    }

    /// <summary>A realistic sample diamond for test uploads.</summary>
    public static Diamond SampleDiamond() => new()
    {
        StockNumber = "TEST-0001",
        DiamondCode = "TEST-0001",
        Carat = 1.01m,
        Shape = "Round",
        Color = "G",
        Clarity = "VS1",
        Cut = "Excellent",
        Polish = "Excellent",
        Symmetry = "Excellent",
        Fluorescence = "None",
        Lab = "GIA",
        CertificateNumber = "0000000000",
        Length = 6.42m,
        Width = 6.45m,
        Depth = 3.98m,
        Table = 57m,
        DepthPercentage = 61.8m,
        Price = 5000m,
        Currency = "USD",
        Availability = "Available"
    };
}
