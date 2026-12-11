using System.Text.Json;
using DiamondApiManager.Application.Common;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Mapping;
using static DiamondApiManager.Domain.Mapping.CanonicalFields;

namespace DiamondApiManager.MockServer;

/// <summary>
/// Ready-made configurations for the two mock companies. They are NOT built into the desktop app:
/// they ship as an importable JSON file next to the mock server, and are used by automated tests.
/// </summary>
public static class MockCompanies
{
    public static readonly Guid CompanyAId = Guid.Parse("a0000000-0000-4000-8000-00000000000a");
    public static readonly Guid CompanyBId = Guid.Parse("b0000000-0000-4000-8000-00000000000b");

    private static Dictionary<string, string> Map(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);

    private static readonly (string, string)[] ShapeCodes = [("RD", "Round"), ("PR", "Princess"), ("OV", "Oval"), ("EM", "Emerald"), ("CU", "Cushion"), ("PS", "Pear")];
    private static readonly (string, string)[] GradeCodes = [("EX", "Excellent"), ("VG", "Very Good"), ("G", "Good")];
    private static readonly (string, string)[] FluorCodes = [("NON", "None"), ("FNT", "Faint"), ("MED", "Medium"), ("STG", "Strong")];

    private static (string, string)[] Reverse((string A, string B)[] pairs) => pairs.Select(p => (p.B, p.A)).ToArray();

    private static FieldMapping Coded(string field, string path, (string, string)[] map, bool required = false) =>
        new(field, path, required) { Transform = ValueTransform.ValueMap, ValueMap = Map(map) };

    /// <summary>Company A: bearer token (or OAuth2 when <paramref name="useOAuth"/>), page-number pagination, bulk envelope upload.</summary>
    public static Company CompanyA(string baseUrl, bool useOAuth = false)
    {
        var auth = useOAuth
            ? new AuthSettings { Type = AuthType.OAuth2ClientCredentials, ClientId = MockApiServer.CompanyAClientId, TokenUrl = $"{baseUrl}/company-a/oauth/token" }
            : new AuthSettings { Type = AuthType.BearerToken };
        return new Company
        {
            Id = CompanyAId,
            Name = "Mock Company A (Brilliance Gems)",
            Code = "MOCK-A",
            Description = "MOCK – local test company A. Bearer token, page-number pagination, bulk upload with per-record results.",
            ContactInfo = "Mock server – no real contact",
            DefaultMarkupPercent = null,
            GetApi = new ApiEndpointConfig
            {
                EndpointUrl = $"{baseUrl}/company-a/api/v1/diamonds",
                HttpMethod = "GET",
                Auth = auth,
                TimeoutSeconds = 30,
                RecordsPath = "data.diamonds",
                Pagination = new PaginationSettings { Mode = PaginationMode.PageNumber, PageParam = "page", PageSizeParam = "pageSize", FirstPage = 1, PageSize = 50, TotalPagesPath = "totalPages", TotalCountPath = "totalCount" },
                Filters =
                [
                    new() { Filter = SearchFilterKind.Shape, QueryParam = "shape" },
                    new() { Filter = SearchFilterKind.Color, QueryParam = "color" },
                    new() { Filter = SearchFilterKind.CaratMin, QueryParam = "min_carat" },
                    new() { Filter = SearchFilterKind.CaratMax, QueryParam = "max_carat" },
                    new() { Filter = SearchFilterKind.PriceMin, QueryParam = "min_price" },
                    new() { Filter = SearchFilterKind.PriceMax, QueryParam = "max_price" }
                ],
                Mapping = new MappingProfile
                {
                    Fields =
                    [
                        new(StockNumber, "stock_no", true),
                        new(DiamondCode, "stock_no"),
                        new(Carat, "carat", true),
                        Coded(Shape, "shape", ShapeCodes, true),
                        new(Color, "color"),
                        new(Clarity, "clarity"),
                        Coded(Cut, "cut", GradeCodes),
                        Coded(Polish, "polish", GradeCodes),
                        Coded(Symmetry, "symmetry", GradeCodes),
                        Coded(Fluorescence, "fluorescence", FluorCodes),
                        new(Lab, "lab"),
                        new(CertificateNumber, "certificate_no"),
                        new(Length, "measurements.length"),
                        new(Width, "measurements.width"),
                        new(Depth, "measurements.depth"),
                        new(Table, "table"),
                        new(DepthPercentage, "depth_pct"),
                        new(Price, "price", true),
                        new(Currency, "currency") { DefaultValue = "USD" },
                        new(Availability, "status")
                    ]
                },
                SampleJson = """{ "success": true, "page": 1, "totalPages": 5, "data": { "diamonds": [ { "stock_no": "A1001", "carat": 1.01, "shape": "RD", "color": "G", "clarity": "VS1", "cut": "EX", "polish": "EX", "symmetry": "VG", "fluorescence": "NON", "lab": "GIA", "certificate_no": "2141234567", "measurements": { "length": 6.45, "width": 6.48, "depth": 3.99 }, "table": 57.0, "depth_pct": 61.8, "price": 5230.00, "currency": "USD", "status": "Available" } ] } }"""
            },
            PostApi = new ApiEndpointConfig
            {
                EndpointUrl = $"{baseUrl}/company-a/api/v1/diamonds/bulk",
                HttpMethod = "POST",
                Auth = JsonSerializer.Deserialize<AuthSettings>(JsonSerializer.Serialize(auth))!,
                TimeoutSeconds = 30,
                Payload = new PostPayloadSettings
                {
                    Mode = PayloadMode.Envelope,
                    EnvelopeArrayPath = "items",
                    EnvelopeFields = [new("source", "DiamondApiManager")],
                    BatchSize = 25,
                    RecordResultsPath = "results",
                    RecordIdPath = "stock_no",
                    RecordStatusPath = "status",
                    RecordSuccessValue = "accepted",
                    RecordErrorPath = "message",
                    ErrorMessagePath = "error",
                    IdempotencyHeaderName = "Idempotency-Key",
                    TestModeHeaderName = "X-Test-Mode",
                    TestModeHeaderValue = "true",
                    ExpectedSuccessExample = """{ "success": true, "results": [ { "stock_no": "A1001", "status": "accepted" } ] }""",
                    ExpectedErrorExample = """{ "success": true, "results": [ { "stock_no": "A1002", "status": "rejected", "message": "carat must be greater than 0." } ] }"""
                },
                Mapping = new MappingProfile
                {
                    KeepUnmappedAsAttributes = false,
                    Fields =
                    [
                        new(StockNumber, "stock_no", true),
                        new(Carat, "carat", true),
                        Coded(Shape, "shape", Reverse(ShapeCodes), true),
                        new(Color, "color"),
                        new(Clarity, "clarity"),
                        Coded(Cut, "cut", Reverse(GradeCodes)),
                        new(Lab, "lab"),
                        new(CertificateNumber, "certificate_no"),
                        new(Length, "measurements.length"),
                        new(Width, "measurements.width"),
                        new(Depth, "measurements.depth"),
                        new(FinalPrice, "price", true),
                        new(Currency, "currency") { DefaultValue = "USD" }
                    ]
                }
            }
        };
    }

    /// <summary>Company B: API key header, offset pagination, single-record upload.</summary>
    public static Company CompanyB(string baseUrl) => new()
    {
        Id = CompanyBId,
        Name = "Mock Company B (Starlight Diamonds)",
        Code = "MOCK-B",
        Description = "MOCK – local test company B. API key, offset pagination, nested data, one record per upload request.",
        ContactInfo = "Mock server – no real contact",
        DefaultMarkupPercent = 3m,
        GetApi = new ApiEndpointConfig
        {
            EndpointUrl = $"{baseUrl}/company-b/inventory",
            HttpMethod = "GET",
            Auth = new AuthSettings { Type = AuthType.ApiKey, ApiKeyName = "X-API-KEY", ApiKeyLocation = ApiKeyLocation.Header },
            TimeoutSeconds = 30,
            RecordsPath = "items",
            Pagination = new PaginationSettings { Mode = PaginationMode.OffsetLimit, OffsetParam = "offset", LimitParam = "limit", PageSize = 40, TotalCountPath = "meta.total" },
            Filters =
            [
                new() { Filter = SearchFilterKind.Shape, QueryParam = "shape_code" },
                new() { Filter = SearchFilterKind.Color, QueryParam = "colour" },
                new() { Filter = SearchFilterKind.CaratMin, QueryParam = "weight_from" },
                new() { Filter = SearchFilterKind.CaratMax, QueryParam = "weight_to" }
            ],
            Mapping = new MappingProfile
            {
                AdapterName = "MeasurementText",
                Fields =
                [
                    new(DiamondCode, "diamond_code", true),
                    new(StockNumber, "diamond_code"),
                    new(Carat, "weight", true),
                    new(Shape, "specs.shape", true),
                    new(Color, "specs.colour"),
                    new(Clarity, "specs.purity"),
                    new(Cut, "specs.cut_grade"),
                    Coded(Polish, "specs.pol", GradeCodes),
                    Coded(Symmetry, "specs.sym", GradeCodes),
                    new(Fluorescence, "specs.fluo"),
                    new(Lab, "certificate.lab"),
                    new(CertificateNumber, "certificate.number"),
                    new(Table, "table_pct"),
                    new(DepthPercentage, "depth_pct"),
                    new(Price, "asking_price.amount", true),
                    new(Currency, "asking_price.currency") { DefaultValue = "USD" },
                    Coded(Availability, "available", [("true", "Available"), ("false", "Not Available")])
                ]
            },
            SampleJson = """{ "meta": { "total": 180, "next": "/company-b/inventory?offset=40&limit=40" }, "items": [ { "diamond_code": "SD-0001", "weight": "1.23", "specs": { "shape": "Oval", "colour": "F", "purity": "VVS2", "cut_grade": "Excellent", "pol": "EX", "sym": "EX", "fluo": "Faint" }, "certificate": { "lab": "IGI", "number": "LG123456789" }, "dims": "7.10x5.20x3.30", "table_pct": "58", "depth_pct": "62.1", "asking_price": { "amount": "4,150.00", "currency": "USD" }, "available": true } ] }"""
        },
        PostApi = new ApiEndpointConfig
        {
            EndpointUrl = $"{baseUrl}/company-b/inventory/upload",
            HttpMethod = "POST",
            Auth = new AuthSettings { Type = AuthType.ApiKey, ApiKeyName = "X-API-KEY", ApiKeyLocation = ApiKeyLocation.Header },
            TimeoutSeconds = 30,
            Payload = new PostPayloadSettings
            {
                Mode = PayloadMode.SingleObject,
                BatchSize = 1,
                SuccessStatusCodes = [200, 201],
                ErrorMessagePath = "errors[0].message",
                TestModeQueryParam = "dry_run",
                TestModeQueryValue = "true",
                ExpectedSuccessExample = """{ "status": "ok", "id": "B-UP-00001" }""",
                ExpectedErrorExample = """{ "status": "error", "errors": [ { "field": "weight", "message": "weight must be greater than 0" } ] }"""
            },
            Mapping = new MappingProfile
            {
                KeepUnmappedAsAttributes = false,
                Fields =
                [
                    new(StockNumber, "diamond_code", true),
                    new(Carat, "weight", true) { WriteAsString = true },
                    new(Shape, "shape"),
                    new(Color, "colour"),
                    new(Clarity, "purity"),
                    new(Cut, "cut_grade"),
                    new(Lab, "lab"),
                    new(CertificateNumber, "cert_no"),
                    new(FinalPrice, "price.amount", true),
                    new(Currency, "price.currency") { DefaultValue = "USD" }
                ]
            }
        }
    };

    /// <summary>Secret values for the mock companies, keyed like the app's secret store.</summary>
    public static IReadOnlyDictionary<string, string> Secrets(bool companyAUsesOAuth = false) => new Dictionary<string, string>
    {
        [SecretKeys.For(CompanyAId, ApiDirection.Get, companyAUsesOAuth ? SecretKeys.ClientSecret : SecretKeys.BearerToken)] = companyAUsesOAuth ? MockApiServer.CompanyAClientSecret : MockApiServer.CompanyAStaticToken,
        [SecretKeys.For(CompanyAId, ApiDirection.Post, companyAUsesOAuth ? SecretKeys.ClientSecret : SecretKeys.BearerToken)] = companyAUsesOAuth ? MockApiServer.CompanyAClientSecret : MockApiServer.CompanyAStaticToken,
        [SecretKeys.For(CompanyBId, ApiDirection.Get, SecretKeys.ApiKey)] = MockApiServer.CompanyBApiKey,
        [SecretKeys.For(CompanyBId, ApiDirection.Post, SecretKeys.ApiKey)] = MockApiServer.CompanyBApiKey
    };

    /// <summary>
    /// Writes an importable configuration file (Backup &amp; Restore → Import configuration) for both mock companies.
    /// It contains no credentials; the mock tokens are documented in the mock server's help text.
    /// </summary>
    public static void WriteSampleConfiguration(string path, string baseUrl)
    {
        var file = new
        {
            format = "DiamondApiManager.Configuration",
            version = 1,
            exportedAt = DateTimeOffset.Now,
            companies = new[] { CompanyA(baseUrl), CompanyB(baseUrl) },
            encryptedSecrets = (string?)null
        };
        File.WriteAllText(path, JsonSerializer.Serialize(file, JsonDefaults.Options));
    }
}
