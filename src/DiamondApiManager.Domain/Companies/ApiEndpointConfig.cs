using DiamondApiManager.Domain.Mapping;

namespace DiamondApiManager.Domain.Companies;

public enum AuthType
{
    None,
    ApiKey,
    BearerToken,
    Basic,
    OAuth2ClientCredentials
}

public enum ApiKeyLocation
{
    Header,
    QueryString
}

public enum PaginationMode
{
    None,
    PageNumber,
    OffsetLimit,
    NextLink
}

public enum PayloadMode
{
    /// <summary>One request per record; body is a single JSON object.</summary>
    SingleObject,
    /// <summary>Body is a JSON array of records.</summary>
    Array,
    /// <summary>Body is an object with the records array under <see cref="PostPayloadSettings.EnvelopeArrayPath"/>.</summary>
    Envelope
}

public sealed class KeyValueItem
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public KeyValueItem() { }
    public KeyValueItem(string key, string value) { Key = key; Value = value; }
}

/// <summary>
/// Authentication settings. Secret values (passwords, keys, tokens, client secrets) are NEVER
/// stored here; they live in the encrypted secret store keyed by <see cref="SecretKeys"/>.
/// </summary>
public sealed class AuthSettings
{
    public AuthType Type { get; set; } = AuthType.None;
    public string ApiKeyName { get; set; } = "X-Api-Key";
    public ApiKeyLocation ApiKeyLocation { get; set; } = ApiKeyLocation.Header;
    public string? Username { get; set; }
    public string? ClientId { get; set; }
    public string? TokenUrl { get; set; }
    public string? Scope { get; set; }
}

/// <summary>Names of secrets for one endpoint. Values are stored encrypted elsewhere.</summary>
public static class SecretKeys
{
    public const string ApiKey = "apiKey";
    public const string BearerToken = "bearerToken";
    public const string Password = "password";
    public const string ClientSecret = "clientSecret";

    public static string For(Guid companyId, ApiDirection direction, string name)
        => $"{companyId:N}:{direction}:{name}";
}

public enum ApiDirection
{
    Get,
    Post
}

public sealed class PaginationSettings
{
    public PaginationMode Mode { get; set; } = PaginationMode.None;
    public string PageParam { get; set; } = "page";
    public string PageSizeParam { get; set; } = "pageSize";
    public int FirstPage { get; set; } = 1;
    public int PageSize { get; set; } = 100;
    public string OffsetParam { get; set; } = "offset";
    public string LimitParam { get; set; } = "limit";
    /// <summary>Path to total pages (PageNumber mode, optional).</summary>
    public string? TotalPagesPath { get; set; }
    /// <summary>Path to total records (optional, any mode).</summary>
    public string? TotalCountPath { get; set; }
    /// <summary>Path to next URL or cursor (NextLink mode).</summary>
    public string? NextLinkPath { get; set; }
    /// <summary>When NextLink returns a cursor instead of a URL, the query parameter to send it in.</summary>
    public string? CursorParam { get; set; }
    /// <summary>Safety stop to prevent runaway loops.</summary>
    public int MaxPages { get; set; } = 500;
}

public sealed class PostPayloadSettings
{
    public PayloadMode Mode { get; set; } = PayloadMode.Array;
    public int BatchSize { get; set; } = 50;
    /// <summary>Envelope mode: dotted path of the array inside the body, e.g. "data.items".</summary>
    public string EnvelopeArrayPath { get; set; } = "items";
    /// <summary>Envelope mode: extra fixed properties, e.g. source=ourcompany.</summary>
    public List<KeyValueItem> EnvelopeFields { get; set; } = [];

    /// <summary>HTTP status codes treated as success. Empty = any 2xx.</summary>
    public List<int> SuccessStatusCodes { get; set; } = [];
    /// <summary>Optional path in the response that must equal <see cref="SuccessValue"/> for success.</summary>
    public string? SuccessFlagPath { get; set; }
    public string? SuccessValue { get; set; }
    /// <summary>Path to an error message in an error response.</summary>
    public string? ErrorMessagePath { get; set; }

    /// <summary>Path to per-record results array (for bulk responses with partial success).</summary>
    public string? RecordResultsPath { get; set; }
    /// <summary>Within one record result: path of the record identifier (matches StockNumber/DiamondCode sent).</summary>
    public string? RecordIdPath { get; set; }
    /// <summary>Within one record result: path of the status field.</summary>
    public string? RecordStatusPath { get; set; }
    /// <summary>Value of the status field that means accepted (case-insensitive). Others are failures.</summary>
    public string? RecordSuccessValue { get; set; }
    /// <summary>Within one record result: path of the error message.</summary>
    public string? RecordErrorPath { get; set; }
    /// <summary>Canonical field used as the record identifier to match results ("StockNumber" by default).</summary>
    public string RecordKeyField { get; set; } = "StockNumber";

    /// <summary>Header name for company-supported idempotency keys (e.g. "Idempotency-Key"). Empty = unsupported.</summary>
    public string? IdempotencyHeaderName { get; set; }

    /// <summary>
    /// How the company's API is put in test mode. A POST test is refused unless at least one is configured,
    /// so a connection test can never create real inventory.
    /// </summary>
    public string? TestModeHeaderName { get; set; }
    public string? TestModeHeaderValue { get; set; }
    public string? TestModeQueryParam { get; set; }
    public string? TestModeQueryValue { get; set; }
    public string? TestEndpointUrl { get; set; }

    public bool HasTestMode =>
        !string.IsNullOrWhiteSpace(TestEndpointUrl)
        || !string.IsNullOrWhiteSpace(TestModeHeaderName)
        || !string.IsNullOrWhiteSpace(TestModeQueryParam);

    /// <summary>Example of the company's expected success response (documentation only).</summary>
    public string? ExpectedSuccessExample { get; set; }
    /// <summary>Example of the company's expected error response (documentation only).</summary>
    public string? ExpectedErrorExample { get; set; }
}

/// <summary>Configuration of one external API endpoint (GET or POST) for a company.</summary>
public sealed class ApiEndpointConfig
{
    public string EndpointUrl { get; set; } = string.Empty;
    public string HttpMethod { get; set; } = "GET";
    public AuthSettings Auth { get; set; } = new();
    public List<KeyValueItem> Headers { get; set; } = [];
    public List<KeyValueItem> QueryParameters { get; set; } = [];
    public int TimeoutSeconds { get; set; } = 60;
    /// <summary>
    /// Servers (e.g. "http://192.168.1.20:8080") the user allowed to receive credentials without encryption.
    /// Bound to the address, so changing the URL asks again.
    /// </summary>
    public List<string> InsecureHttpAllowedFor { get; set; } = [];

    // ---- GET specific ----
    public PaginationSettings Pagination { get; set; } = new();
    /// <summary>Dotted path to the array of diamonds in the response ("" = response root is the array or a single object).</summary>
    public string RecordsPath { get; set; } = string.Empty;
    /// <summary>Which search filters this company supports and the query parameter name for each.</summary>
    public List<FilterParameter> Filters { get; set; } = [];

    // ---- POST specific ----
    public PostPayloadSettings Payload { get; set; } = new();

    /// <summary>Field mapping between this company's JSON and our canonical diamond.</summary>
    public MappingProfile Mapping { get; set; } = new();

    /// <summary>Example response/payload JSON used for mapping preview (documentation of the response structure).</summary>
    public string? SampleJson { get; set; }

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!Uri.TryCreate(EndpointUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
            errors.Add("Endpoint URL must be a full http(s) address.");
        if (TimeoutSeconds is < 1 or > 600) errors.Add("Timeout must be between 1 and 600 seconds.");
        if (Auth.Type == AuthType.OAuth2ClientCredentials && !Uri.TryCreate(Auth.TokenUrl, UriKind.Absolute, out _))
            errors.Add("OAuth 2.0 requires a valid token URL.");
        if (Auth.Type == AuthType.OAuth2ClientCredentials && string.IsNullOrWhiteSpace(Auth.ClientId))
            errors.Add("OAuth 2.0 requires a client ID.");
        if (Auth.Type == AuthType.Basic && string.IsNullOrWhiteSpace(Auth.Username))
            errors.Add("Basic authentication requires a username.");
        if (Auth.Type == AuthType.ApiKey && string.IsNullOrWhiteSpace(Auth.ApiKeyName))
            errors.Add("API key authentication requires the header or parameter name.");
        if (Pagination.Mode != PaginationMode.None && Pagination.PageSize is < 1 or > 10000)
            errors.Add("Page size must be between 1 and 10000.");
        if (Payload.BatchSize is < 1 or > 10000) errors.Add("Batch size must be between 1 and 10000.");
        foreach (var dup in Mapping.Fields.Where(f => !string.IsNullOrWhiteSpace(f.CanonicalField))
                     .GroupBy(f => f.CanonicalField, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            errors.Add($"Field '{dup.Key}' is mapped more than once.");
        return errors;
    }
}

/// <summary>A search filter the company supports, e.g. CaratMin → "min_carat".</summary>
public sealed class FilterParameter
{
    public SearchFilterKind Filter { get; set; }
    public string QueryParam { get; set; } = string.Empty;
}

public enum SearchFilterKind
{
    CaratMin,
    CaratMax,
    Shape,
    Color,
    Clarity,
    Cut,
    Polish,
    PriceMin,
    PriceMax,
    CertificateNumber,
    Availability
}
