using System.Text.Json.Nodes;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Download;
using DiamondApiManager.Application.Mapping;
using DiamondApiManager.Application.Upload;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Mapping;
using DiamondApiManager.Infrastructure.Storage;

namespace DiamondApiManager.UnitTests;

public class DownloadServiceTests
{
    private static Company Company(PaginationSettings pg, params FilterParameter[] filters) => new()
    {
        Name = "Test Co", Code = "T",
        GetApi = new ApiEndpointConfig
        {
            EndpointUrl = "https://api.test/diamonds?fixed=1",
            RecordsPath = "items",
            Pagination = pg,
            Filters = [.. filters],
            Mapping = new MappingProfile
            {
                Fields =
                [
                    new(CanonicalFields.StockNumber, "id", true),
                    new(CanonicalFields.Carat, "ct"),
                    new(CanonicalFields.Shape, "shape") { Transform = ValueTransform.ValueMap, ValueMap = new() { ["RD"] = "Round", ["OV"] = "Oval" } },
                    new(CanonicalFields.Price, "price")
                ]
            }
        }
    };

    private static JsonObject Page(int start, int count, int? totalPages = null)
    {
        var arr = new JsonArray();
        for (var i = start; i < start + count; i++)
            arr.Add(new JsonObject { ["id"] = $"S{i}", ["ct"] = 1 + i % 3, ["shape"] = i % 2 == 0 ? "RD" : "OV", ["price"] = 1000 + i });
        var o = new JsonObject { ["items"] = arr };
        if (totalPages.HasValue) o["totalPages"] = totalPages.Value;
        return o;
    }

    [Fact]
    public async Task Page_number_pagination_stops_at_total_pages_and_maps_records()
    {
        var api = new FakeApiClient((req, n) => FakeApiClient.Json(200, Page((n - 1) * 10, 10, totalPages: 3)));
        var svc = new DownloadService(api, new MappingEngine(), new MemoryHistory());
        var co = Company(new PaginationSettings { Mode = PaginationMode.PageNumber, PageSize = 10, TotalPagesPath = "totalPages" });
        var r = await svc.FetchAsync(co, new SearchCriteria(), 1000, null, CancellationToken.None);
        Assert.True(r.Success, r.Error);
        Assert.Equal(3, api.Requests.Count);
        Assert.Equal(30, r.Diamonds.Count);
        Assert.Contains("fixed=1", api.Requests[0].Url);
        Assert.Contains("page=2", api.Requests[1].Url);
        Assert.Equal("Round", r.Diamonds[0].Shape);
    }

    [Fact]
    public async Task Stops_at_requested_count()
    {
        var api = new FakeApiClient((req, n) => FakeApiClient.Json(200, Page((n - 1) * 10, 10)));
        var svc = new DownloadService(api, new MappingEngine(), new MemoryHistory());
        var r = await svc.FetchAsync(Company(new PaginationSettings { Mode = PaginationMode.OffsetLimit, PageSize = 10 }), new SearchCriteria(), 25, null, CancellationToken.None);
        Assert.Equal(25, r.Diamonds.Count);
        Assert.Equal(3, api.Requests.Count);
        Assert.Contains("offset=20", api.Requests[2].Url);
    }

    [Fact]
    public async Task Only_supported_filters_are_sent_with_company_codes_and_others_applied_locally()
    {
        var api = new FakeApiClient((req, n) => FakeApiClient.Json(200, Page(0, 10)));
        var svc = new DownloadService(api, new MappingEngine(), new MemoryHistory());
        var co = Company(new PaginationSettings(), new FilterParameter { Filter = SearchFilterKind.Shape, QueryParam = "shape" });
        var r = await svc.FetchAsync(co, new SearchCriteria { Shape = "Round", PriceMin = 1005m }, 100, null, CancellationToken.None);
        var url = api.Requests.Single().Url;
        Assert.Contains("shape=RD", url);          // canonical "Round" translated back to the company's code
        Assert.DoesNotContain("1005", url);       // unsupported filter not sent
        Assert.Contains(r.Warnings, w => w.Contains("Price from"));
        Assert.All(r.Diamonds, d => Assert.True(d.Price >= 1005m));
        Assert.Equal(5, r.Diamonds.Count);
    }

    [Fact]
    public async Task Next_link_pagination_follows_links()
    {
        var api = new FakeApiClient((req, n) =>
        {
            var page = Page((n - 1) * 5, 5);
            page["next"] = n < 3 ? $"/diamonds?cursor=c{n}" : null;
            return FakeApiClient.Json(200, page);
        });
        var svc = new DownloadService(api, new MappingEngine(), new MemoryHistory());
        var r = await svc.FetchAsync(Company(new PaginationSettings { Mode = PaginationMode.NextLink, NextLinkPath = "next", PageSize = 5 }), new SearchCriteria(), 100, null, CancellationToken.None);
        Assert.Equal(15, r.Diamonds.Count);
        Assert.Equal("https://api.test/diamonds?cursor=c1", api.Requests[1].Url);
    }

    [Fact]
    public async Task Invalid_json_and_http_errors_are_reported_plainly()
    {
        var bad = new DownloadService(new FakeApiClient((_, _) => FakeApiClient.Text(200, "<html>oops")), new MappingEngine(), new MemoryHistory());
        var r = await bad.FetchAsync(Company(new PaginationSettings()), new SearchCriteria(), 10, null, CancellationToken.None);
        Assert.Contains("not valid JSON", r.Error);

        var denied = new DownloadService(new FakeApiClient((_, _) => new ApiResponse { StatusCode = 401, ErrorKind = ApiErrorKind.Authentication, ErrorMessage = "401" }), new MappingEngine(), new MemoryHistory());
        var r2 = await denied.FetchAsync(Company(new PaginationSettings()), new SearchCriteria(), 10, null, CancellationToken.None);
        Assert.Contains("rejected the credentials", r2.Error);
    }

    [Fact]
    public async Task Company_default_markup_is_applied_once_and_cancellation_is_respected()
    {
        var api = new FakeApiClient((_, _) => FakeApiClient.Json(200, Page(0, 2)));
        var svc = new DownloadService(api, new MappingEngine(), new MemoryHistory());
        var co = Company(new PaginationSettings());
        co.DefaultMarkupPercent = 10m;
        var r = await svc.FetchAsync(co, new SearchCriteria(), 10, null, CancellationToken.None);
        Assert.Equal(1100m, r.Diamonds[0].FinalPrice);
        Assert.Equal(MarkupSource.CompanyDefault, r.Diamonds[0].MarkupSource);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = await svc.FetchAsync(co, new SearchCriteria(), 10, null, cts.Token);
        Assert.True(cancelled.Cancelled);
    }
}

public class UploadServiceTests
{
    private static Company Company(PayloadMode mode, int batch = 10, string? idem = null) => new()
    {
        Name = "Up Co", Code = "UP",
        PostApi = new ApiEndpointConfig
        {
            EndpointUrl = "https://api.test/upload",
            HttpMethod = "POST",
            Payload = new PostPayloadSettings
            {
                Mode = mode, BatchSize = batch, EnvelopeArrayPath = "data.items", EnvelopeFields = [new("source", "us")],
                RecordResultsPath = "results", RecordIdPath = "id", RecordStatusPath = "status", RecordSuccessValue = "ok", RecordErrorPath = "error",
                IdempotencyHeaderName = idem, TestModeHeaderName = "X-Test", TestModeHeaderValue = "1"
            },
            Mapping = new MappingProfile { Fields = [new(CanonicalFields.StockNumber, "id", true), new(CanonicalFields.Carat, "carat", true), new(CanonicalFields.FinalPrice, "price", true)] }
        }
    };

    private static List<Diamond> Diamonds(int n) => Enumerable.Range(1, n)
        .Select(i => new Diamond { StockNumber = $"S{i}", Carat = 1m, Price = 100m * i, SourceRow = i + 1 }).ToList();

    private static (UploadService Svc, FakeApiClient Api, TempDir Tmp) Build(Func<ApiRequest, int, ApiResponse> respond)
    {
        var tmp = new TempDir();
        var paths = tmp.AppPaths();
        var api = new FakeApiClient(respond);
        return (new UploadService(api, new MappingEngine(), new MemoryHistory(), new JsonUploadLedger(paths), new JsonUploadSessionStore(paths)), api, tmp);
    }

    private static ApiResponse AllOk(ApiRequest req, int _)
    {
        var body = JsonNode.Parse(req.JsonBody!)!;
        var items = body is JsonArray a ? a : body is JsonObject o && o["data"]?["items"] is JsonArray e ? e : new JsonArray(body.DeepClone());
        var results = new JsonArray(items.Select(i => (JsonNode)new JsonObject { ["id"] = i!["id"]!.ToString(), ["status"] = "ok" }).ToArray());
        return FakeApiClient.Json(200, new JsonObject { ["results"] = results });
    }

    [Theory]
    [InlineData(PayloadMode.SingleObject, 7)]
    [InlineData(PayloadMode.Array, 3)]
    [InlineData(PayloadMode.Envelope, 3)]
    public async Task Payload_modes_and_batching(PayloadMode mode, int expectedRequests)
    {
        var (svc, api, tmp) = Build(AllOk);
        var co = Company(mode, batch: 3);
        var session = await svc.PrepareAsync(co, Diamonds(7), new UploadOptions());
        await svc.SendAsync(co, session, null, CancellationToken.None);
        Assert.Equal(expectedRequests, api.Requests.Count);
        Assert.Equal(7, session.SuccessCount);
        var first = JsonNode.Parse(api.Requests[0].JsonBody!)!;
        switch (mode)
        {
            case PayloadMode.SingleObject: Assert.Equal("S1", first["id"]!.ToString()); break;
            case PayloadMode.Array: Assert.Equal(3, first.AsArray().Count); break;
            case PayloadMode.Envelope:
                Assert.Equal("us", first["source"]!.ToString());
                Assert.Equal(3, first["data"]!["items"]!.AsArray().Count);
                break;
        }
    }

    [Fact]
    public async Task Partial_bulk_success_is_tracked_per_record()
    {
        var (svc, _, tmp) = Build((req, _) =>
        {
            var items = JsonNode.Parse(req.JsonBody!)!.AsArray();
            var results = new JsonArray(items.Select(i =>
            {
                var id = i!["id"]!.ToString();
                return (JsonNode)(id == "S2"
                    ? new JsonObject { ["id"] = id, ["status"] = "rejected", ["error"] = "carat too small" }
                    : new JsonObject { ["id"] = id, ["status"] = "ok" });
            }).Where(n => n["id"]!.ToString() != "S3").ToArray()); // S3 missing from response
            return FakeApiClient.Json(200, new JsonObject { ["results"] = results });
        });
        var co = Company(PayloadMode.Array);
        var s = await svc.PrepareAsync(co, Diamonds(4), new UploadOptions());
        await svc.SendAsync(co, s, null, CancellationToken.None);
        Assert.Equal(UploadRecordStatus.Success, s.Records[0].Status);
        Assert.Equal(UploadRecordStatus.Failed, s.Records[1].Status);
        Assert.Equal("carat too small", s.Records[1].Message);
        Assert.True(s.Records[1].CanRetrySafely);
        Assert.Equal(UploadRecordStatus.Unknown, s.Records[2].Status);
        Assert.False(s.Records[2].CanRetrySafely); // no idempotency → not safe
        Assert.Equal(UploadRecordStatus.Success, s.Records[3].Status);
    }

    [Fact]
    public async Task Timeout_and_server_error_mark_unknown_and_never_auto_retry()
    {
        var calls = 0;
        var (svc, api, tmp) = Build((_, n) =>
        {
            calls++;
            return n == 1 ? ApiResponse.Fail(ApiErrorKind.Timeout, "timeout") : FakeApiClient.Json(500, new JsonObject { ["error"] = "boom" });
        });
        var co = Company(PayloadMode.Array, batch: 2);
        var s = await svc.PrepareAsync(co, Diamonds(4), new UploadOptions());
        await svc.SendAsync(co, s, null, CancellationToken.None);
        Assert.Equal(2, calls);
        Assert.All(s.Records, r => Assert.Equal(UploadRecordStatus.Unknown, r.Status));
        Assert.All(s.Records, r => Assert.False(r.CanRetrySafely));
        var retry = await svc.PrepareRetryAsync(co, s, includeUnconfirmed: false);
        Assert.Empty(retry.Records);
    }

    [Fact]
    public async Task With_idempotency_keys_unknown_records_are_safe_to_retry_and_key_is_stable()
    {
        var (svc, api, tmp) = Build((req, n) => n == 1 ? ApiResponse.Fail(ApiErrorKind.Network, "reset") : AllOk(req, n));
        var co = Company(PayloadMode.Array, batch: 5, idem: "Idempotency-Key");
        var s = await svc.PrepareAsync(co, Diamonds(2), new UploadOptions());
        await svc.SendAsync(co, s, null, CancellationToken.None);
        Assert.All(s.Records, r => Assert.True(r.CanRetrySafely));
        var retry = await svc.PrepareRetryAsync(co, s, includeUnconfirmed: false);
        await svc.SendAsync(co, retry, null, CancellationToken.None);
        Assert.Equal(2, retry.SuccessCount);
        Assert.Equal(api.Requests[0].ExtraHeaders["Idempotency-Key"], api.Requests[1].ExtraHeaders["Idempotency-Key"]);
    }

    [Fact]
    public async Task Already_accepted_identical_records_are_skipped_unless_overridden()
    {
        var (svc, api, tmp) = Build(AllOk);
        var co = Company(PayloadMode.Array);
        var first = await svc.PrepareAsync(co, Diamonds(3), new UploadOptions());
        await svc.SendAsync(co, first, null, CancellationToken.None);

        var second = await svc.PrepareAsync(co, Diamonds(3), new UploadOptions());
        Assert.All(second.Records, r => Assert.Equal(UploadRecordStatus.Skipped, r.Status));

        var changed = Diamonds(3);
        changed[0].SetManualFinalPrice(999m);
        var third = await svc.PrepareAsync(co, changed, new UploadOptions());
        Assert.Equal(UploadRecordStatus.Pending, third.Records[0].Status); // data changed → allowed
        Assert.Equal(UploadRecordStatus.Skipped, third.Records[1].Status);

        var forced = await svc.PrepareAsync(co, Diamonds(3), new UploadOptions { AllowResendOfAccepted = true });
        Assert.All(forced.Records, r => Assert.Equal(UploadRecordStatus.Pending, r.Status));
    }

    [Fact]
    public async Task Invalid_and_duplicate_records_are_not_sent()
    {
        var (svc, api, tmp) = Build(AllOk);
        var list = Diamonds(3);
        list[1].Carat = null;                                       // required by mapping
        list.Add(new Diamond { StockNumber = "S1", Carat = 1m, Price = 5m }); // duplicate key
        var co = Company(PayloadMode.Array);
        var s = await svc.PrepareAsync(co, list, new UploadOptions());
        Assert.Equal(UploadRecordStatus.Invalid, s.Records[1].Status);
        Assert.Equal(UploadRecordStatus.Invalid, s.Records[3].Status);
        Assert.Contains("Duplicate", s.Records[3].Message);
        await svc.SendAsync(co, s, null, CancellationToken.None);
        Assert.Equal(2, JsonNode.Parse(api.Requests.Single().JsonBody!)!.AsArray().Count);
    }

    [Fact]
    public async Task Test_mode_sends_test_header_and_does_not_touch_ledger()
    {
        var (svc, api, tmp) = Build(AllOk);
        var co = Company(PayloadMode.Array);
        var s = await svc.PrepareAsync(co, Diamonds(1), new UploadOptions { TestMode = true });
        await svc.SendAsync(co, s, null, CancellationToken.None);
        Assert.Equal("1", api.Requests[0].ExtraHeaders["X-Test"]);
        var live = await svc.PrepareAsync(co, Diamonds(1), new UploadOptions());
        Assert.Equal(UploadRecordStatus.Pending, live.Records[0].Status);
    }

    [Fact]
    public async Task Authentication_failure_stops_the_upload_and_leaves_rest_pending()
    {
        var (svc, api, tmp) = Build((_, _) => new ApiResponse { StatusCode = 401, ErrorKind = ApiErrorKind.Authentication, ErrorMessage = "denied" });
        var co = Company(PayloadMode.Array, batch: 2);
        var s = await svc.PrepareAsync(co, Diamonds(6), new UploadOptions());
        await svc.SendAsync(co, s, null, CancellationToken.None);
        Assert.Single(api.Requests);
        Assert.Equal(2, s.FailedCount);
        Assert.Equal(4, s.PendingCount);
    }

    [Fact]
    public void Idempotency_key_depends_on_content()
    {
        var id = Guid.NewGuid();
        UploadRecord R(string k, string h) => new() { Key = k, PayloadHash = h };
        Assert.Equal(UploadService.IdempotencyKey(id, [R("a", "1")], false), UploadService.IdempotencyKey(id, [R("a", "1")], false));
        Assert.NotEqual(UploadService.IdempotencyKey(id, [R("a", "1")], false), UploadService.IdempotencyKey(id, [R("a", "2")], false));
        Assert.NotEqual(UploadService.IdempotencyKey(id, [R("a", "1")], false), UploadService.IdempotencyKey(id, [R("a", "1")], true));
    }
}
