using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Common;
using DiamondApiManager.Application.Mapping;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Mapping;

namespace DiamondApiManager.Application.Download;

public sealed record DownloadProgress(int Page, int Received, int Target, string Message);

public sealed class DownloadResult
{
    public List<Diamond> Diamonds { get; } = [];
    public int PagesFetched { get; set; }
    public int RawRecords { get; set; }
    public int InvalidCount => Diamonds.Count(d => !d.IsValid);
    public List<string> Warnings { get; } = [];
    public string? Error { get; set; }
    public ApiErrorKind ErrorKind { get; set; }
    public bool Cancelled { get; set; }
    public bool Success => Error is null && !Cancelled;
    public TimeSpan Duration { get; set; }
}

/// <summary>GET workflow: request → pagination → records → canonical mapping → validation → local filters.</summary>
public sealed class DownloadService(IApiClient api, MappingEngine mapper, IApiHistoryStore history)
{
    public async Task<DownloadResult> FetchAsync(Company company, SearchCriteria criteria, int maxCount,
        IProgress<DownloadProgress>? progress, CancellationToken ct, bool applyCompanyDefaultMarkup = true)
    {
        var result = new DownloadResult();
        var sw = Stopwatch.StartNew();
        if (!company.HasGet || company.GetApi is null)
        {
            result.Error = $"{company.Name} has no download (GET) API configured.";
            result.ErrorKind = ApiErrorKind.Configuration;
            return result;
        }
        var cfg = company.GetApi;
        maxCount = Math.Clamp(maxCount, 1, 1_000_000);

        // Split filters: supported → query parameters, unsupported → applied locally after mapping.
        var queryParams = cfg.QueryParameters.Where(q => !string.IsNullOrWhiteSpace(q.Key))
            .Select(q => new KeyValuePair<string, string>(q.Key, q.Value)).ToList();
        var localFilters = new List<(SearchFilterKind Kind, string Value)>();
        foreach (var (kind, value) in criteria.ActiveFilters())
        {
            var fp = cfg.Filters.FirstOrDefault(f => f.Filter == kind && !string.IsNullOrWhiteSpace(f.QueryParam));
            if (fp is null)
            {
                localFilters.Add((kind, value));
                result.Warnings.Add($"{company.Name} does not support the '{FilterLabel(kind)}' filter; it is applied on this computer after download.");
                continue;
            }
            queryParams.Add(new(fp.QueryParam, ToCompanyValue(cfg.Mapping, kind, value)));
        }

        var pg = cfg.Pagination;
        var page = pg.FirstPage;
        var offset = 0;
        string? nextUrl = null;
        var context = new ApiCallContext(company, ApiDirection.Get, HistoryCategory.GetRequest);

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var remaining = maxCount - result.Diamonds.Count;
                var url = BuildPageUrl(cfg, queryParams, pg, page, offset, nextUrl, remaining);
                progress?.Report(new(result.PagesFetched + 1, result.Diamonds.Count, maxCount,
                    $"Requesting page {result.PagesFetched + 1} from {company.Name}…"));

                var response = await api.SendAsync(context, cfg, new ApiRequest { Method = ToMethod(cfg.HttpMethod), Url = url }, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatus)
                {
                    result.Error = Describe(company, response);
                    result.ErrorKind = response.ErrorKind;
                    break;
                }

                JsonNode? root;
                try { root = JsonNode.Parse(response.Body ?? string.Empty); }
                catch (JsonException)
                {
                    result.Error = $"{company.Name} returned a response that is not valid JSON. Check the endpoint URL, or contact the company.";
                    result.ErrorKind = ApiErrorKind.HttpError;
                    break;
                }

                var records = MappingEngine.ExtractRecords(root, cfg.RecordsPath);
                if (result.PagesFetched == 0 && records.Count == 0 && JsonPath.Get(root, cfg.RecordsPath) is null && !string.IsNullOrWhiteSpace(cfg.RecordsPath))
                    result.Warnings.Add($"No data was found at '{cfg.RecordsPath}' in the response. Check 'Records path' in the API configuration.");

                result.PagesFetched++;
                result.RawRecords += records.Count;

                foreach (var rec in records)
                {
                    var d = mapper.ToCanonical(rec, cfg.Mapping, company.Code);
                    if (string.IsNullOrWhiteSpace(d.Currency)) d.Currency = company.DefaultCurrency;
                    if (localFilters.Count > 0 && !localFilters.All(f => SearchCriteria.Matches(d, f.Kind, f.Value))) continue;
                    DiamondValidator.Validate(d, MappingEngine.RequiredFields(cfg.Mapping));
                    if (applyCompanyDefaultMarkup && company.DefaultMarkupPercent is { } m)
                        d.ApplyMarkup(m, MarkupSource.CompanyDefault);
                    result.Diamonds.Add(d);
                    if (result.Diamonds.Count >= maxCount) break;
                }
                progress?.Report(new(result.PagesFetched, result.Diamonds.Count, maxCount,
                    $"Received {result.Diamonds.Count:N0} diamonds ({result.PagesFetched} page(s))"));

                if (result.Diamonds.Count >= maxCount) break;
                if (pg.Mode == PaginationMode.None || records.Count == 0) break;
                if (result.PagesFetched >= pg.MaxPages)
                {
                    result.Warnings.Add($"Stopped after {pg.MaxPages} pages (safety limit).");
                    break;
                }

                switch (pg.Mode)
                {
                    case PaginationMode.PageNumber:
                        if (records.Count < pg.PageSize) goto done;
                        if (TryInt(root, pg.TotalPagesPath) is { } totalPages && page >= totalPages + pg.FirstPage - 1) goto done;
                        if (TryInt(root, pg.TotalCountPath) is { } total1 && result.RawRecords >= total1) goto done;
                        page++;
                        break;
                    case PaginationMode.OffsetLimit:
                        offset += records.Count;
                        if (records.Count < pg.PageSize) goto done;
                        if (TryInt(root, pg.TotalCountPath) is { } total2 && offset >= total2) goto done;
                        break;
                    case PaginationMode.NextLink:
                        var next = ValueConverter.ToText(JsonPath.Get(root, pg.NextLinkPath));
                        if (string.IsNullOrWhiteSpace(next)) goto done;
                        nextUrl = string.IsNullOrWhiteSpace(pg.CursorParam)
                            ? UrlBuilder.Resolve(cfg.EndpointUrl, next)
                            : UrlBuilder.SetParameter(UrlBuilder.Build(cfg.EndpointUrl, queryParams), pg.CursorParam, next);
                        break;
                }
            }
            done:;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result.Cancelled = true;
        }

        result.Duration = sw.Elapsed;
        await history.AddAsync(new ApiHistoryEntry
        {
            Category = HistoryCategory.Download,
            Status = result.Cancelled ? HistoryStatus.Warning
                : result.Error is not null ? (result.Diamonds.Count > 0 ? HistoryStatus.Partial : HistoryStatus.Failed)
                : result.InvalidCount > 0 ? HistoryStatus.Warning : HistoryStatus.Success,
            CompanyId = company.Id,
            CompanyName = company.Name,
            Method = "GET",
            Url = null,
            DurationMs = (long)sw.Elapsed.TotalMilliseconds,
            RecordCount = result.Diamonds.Count,
            SuccessCount = result.Diamonds.Count - result.InvalidCount,
            FailedCount = result.InvalidCount,
            Message = result.Cancelled ? "Download cancelled by user."
                : result.Error ?? $"Downloaded {result.Diamonds.Count:N0} diamonds in {result.PagesFetched} page(s)" +
                  (result.InvalidCount > 0 ? $"; {result.InvalidCount} failed validation." : ".")
        }, CancellationToken.None).ConfigureAwait(false);

        if (result.InvalidCount > 0)
        {
            await history.AddAsync(new ApiHistoryEntry
            {
                Category = HistoryCategory.Validation,
                Status = HistoryStatus.Warning,
                CompanyId = company.Id,
                CompanyName = company.Name,
                RecordCount = result.InvalidCount,
                FailedCount = result.InvalidCount,
                DiamondCodes = result.Diamonds.Where(d => !d.IsValid).Select(d => d.Key).Take(500).ToList(),
                Message = "Validation problems in downloaded data: " + string.Join(" | ",
                    result.Diamonds.Where(d => !d.IsValid).Take(5).Select(d => $"{d.Key}: {d.ValidationSummary}"))
            }, CancellationToken.None).ConfigureAwait(false);
        }
        return result;
    }

    internal static string BuildPageUrl(ApiEndpointConfig cfg, List<KeyValuePair<string, string>> queryParams,
        PaginationSettings pg, int page, int offset, string? nextUrl, int remaining)
    {
        if (pg.Mode == PaginationMode.NextLink && nextUrl is not null) return nextUrl;
        var p = new List<KeyValuePair<string, string>>(queryParams);
        // Always ask for full pages so page/offset arithmetic stays consistent; we stop locally at the requested count.
        var size = pg.PageSize;
        switch (pg.Mode)
        {
            case PaginationMode.PageNumber:
                p.Add(new(pg.PageParam, page.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                if (!string.IsNullOrWhiteSpace(pg.PageSizeParam)) p.Add(new(pg.PageSizeParam, size.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                break;
            case PaginationMode.OffsetLimit:
                p.Add(new(pg.OffsetParam, offset.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                p.Add(new(pg.LimitParam, size.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                break;
            case PaginationMode.NextLink when !string.IsNullOrWhiteSpace(pg.PageSizeParam):
                p.Add(new(pg.PageSizeParam, size.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                break;
        }
        return UrlBuilder.Build(cfg.EndpointUrl, p);
    }

    private static string ToCompanyValue(MappingProfile mapping, SearchFilterKind kind, string value)
    {
        var canonical = kind switch
        {
            SearchFilterKind.Shape => CanonicalFields.Shape,
            SearchFilterKind.Color => CanonicalFields.Color,
            SearchFilterKind.Clarity => CanonicalFields.Clarity,
            SearchFilterKind.Cut => CanonicalFields.Cut,
            SearchFilterKind.Polish => CanonicalFields.Polish,
            SearchFilterKind.Availability => CanonicalFields.Availability,
            _ => null
        };
        if (canonical is null) return value;
        var fm = mapping.Fields.FirstOrDefault(f => string.Equals(f.CanonicalField, canonical, StringComparison.OrdinalIgnoreCase));
        return MappingEngine.ToCompanyCode(fm, value);
    }

    private static int? TryInt(JsonNode? root, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        return ValueConverter.TryParseDecimal(ValueConverter.ToText(JsonPath.Get(root, path)), out var d) ? (int)d : null;
    }

    internal static HttpMethod ToMethod(string? method) =>
        string.IsNullOrWhiteSpace(method) ? HttpMethod.Get : new HttpMethod(method.Trim().ToUpperInvariant());

    public static string FilterLabel(SearchFilterKind kind) => kind switch
    {
        SearchFilterKind.CaratMin => "Carat from",
        SearchFilterKind.CaratMax => "Carat to",
        SearchFilterKind.PriceMin => "Price from",
        SearchFilterKind.PriceMax => "Price to",
        SearchFilterKind.CertificateNumber => "Certificate number",
        _ => kind.ToString()
    };

    /// <summary>Plain-language explanation of a failed call.</summary>
    public static string Describe(Company company, ApiResponse r) => r.ErrorKind switch
    {
        ApiErrorKind.Timeout => $"{company.Name} did not respond in time. Try again, or increase the timeout in API Configuration.",
        ApiErrorKind.Network => $"Could not connect to {company.Name}. Check the internet connection and the endpoint URL. ({r.ErrorMessage})",
        ApiErrorKind.Authentication => $"{company.Name} rejected the credentials. Check them in API Configuration. ({r.ErrorMessage})",
        ApiErrorKind.Configuration => r.ErrorMessage ?? "The API configuration is incomplete.",
        _ => $"{company.Name} returned an error (HTTP {r.StatusCode}). {r.ErrorMessage}".Trim()
    };
}
