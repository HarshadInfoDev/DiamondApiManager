using System.Text.Json.Nodes;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Download;
using DiamondApiManager.Application.Mapping;
using DiamondApiManager.Application.Upload;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Mapping;
using DiamondApiManager.Infrastructure.Files;
using DiamondApiManager.Infrastructure.Security;
using DiamondApiManager.Infrastructure.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace DiamondApiManager.UnitTests;

/// <summary>Regression tests for defects found in the quality audit after 1.0.0.</summary>
public class NumberFormatRegressionTests
{
    [Theory]
    [InlineData("1,05,000", 105000)]         // Indian grouping
    [InlineData("₹ 12,50,000/-", 1250000)]
    [InlineData("1,05,000.50", 105000.50)]
    [InlineData("1.050.000", 1050000)]       // European grouping without decimals
    [InlineData(".90 ct", 0.90)]             // was read as 90 carats
    [InlineData("$.50", 0.50)]
    [InlineData("Rs.4150", 4150)]            // the dot belongs to "Rs.", not to the number
    [InlineData("1,050", 1050)]
    [InlineData("1,05", 1.05)]
    [InlineData("0,900 ct", 0.900)]          // decimal comma, was read as 900 carats
    public void Reads_trade_number_formats(string text, double expected)
    {
        Assert.True(ValueConverter.TryParseDecimal(text, out var value), text);
        Assert.Equal((decimal)expected, value);
    }

    [Theory]
    [InlineData("-$500")]                    // was read as +500
    [InlineData("1.05.0")]
    [InlineData("1,05,00")]
    public void Refuses_unclear_numbers(string text) => Assert.False(ValueConverter.TryParseDecimal(text, out _), text);

    [Theory]
    [InlineData("-1+cmd|' /C calc'!A0", "'-1+cmd|' /C calc'!A0")]
    [InlineData("\t=1+1", "'\t=1+1")]
    [InlineData("-5.5", "-5.5")]
    [InlineData("-", "-")]
    public void Csv_formula_text_is_neutralised(string value, string expected) => Assert.Equal(expected, TableFileService.Escape(value));
}

public class DownloadRegressionTests
{
    private static Company Company(PaginationSettings pg) => new()
    {
        Name = "Test Co", Code = "T",
        GetApi = new ApiEndpointConfig
        {
            EndpointUrl = "https://api.test/diamonds", RecordsPath = "items", Pagination = pg,
            Mapping = new MappingProfile { Fields = [new(CanonicalFields.StockNumber, "id", true)] }
        }
    };

    private static JsonObject Page(int start, int count, int total) => new()
    {
        ["items"] = new JsonArray(Enumerable.Range(start, count).Select(i => (JsonNode)new JsonObject { ["id"] = $"S{i}" }).ToArray()),
        ["total"] = total
    };

    private static Task<DownloadResult> Fetch(FakeApiClient api, PaginationSettings pg, int max = 1000) =>
        new DownloadService(api, new MappingEngine(), new MemoryHistory()).FetchAsync(Company(pg), new SearchCriteria(), max, null, CancellationToken.None);

    [Theory]
    [InlineData(PaginationMode.PageNumber)]
    [InlineData(PaginationMode.OffsetLimit)]
    public async Task All_records_arrive_when_the_company_caps_the_page_size(PaginationMode mode)
    {
        // 100 per page requested, but this company never returns more than 50.
        var api = new FakeApiClient((_, n) => FakeApiClient.Json(200, Page((n - 1) * 50, n < 3 ? 50 : 20, 120)));
        var r = await Fetch(api, new PaginationSettings { Mode = mode, PageSize = 100, TotalCountPath = "total" });
        Assert.Equal(120, r.Diamonds.Count);
        Assert.Equal(3, api.Requests.Count);
    }

    [Theory]
    [InlineData(PaginationMode.PageNumber)]
    [InlineData(PaginationMode.OffsetLimit)]
    [InlineData(PaginationMode.NextLink)]
    public async Task Stops_when_the_company_repeats_the_same_page(PaginationMode mode)
    {
        var api = new FakeApiClient((_, _) =>
        {
            var p = Page(0, 10, 1000);
            p["next"] = "/diamonds?cursor=same";
            return FakeApiClient.Json(200, p);
        });
        var r = await Fetch(api, new PaginationSettings { Mode = mode, PageSize = 10, NextLinkPath = "next" });
        Assert.Equal(10, r.Diamonds.Count);
        Assert.Equal(2, api.Requests.Count);
        Assert.Contains(r.Warnings, w => w.Contains("same page"));
    }

    [Fact]
    public async Task Next_link_to_another_server_is_not_followed()
    {
        var api = new FakeApiClient((_, n) =>
        {
            var p = Page(n * 10, 10, 1000);
            p["next"] = "https://evil.test/collect";
            return FakeApiClient.Json(200, p);
        });
        var r = await Fetch(api, new PaginationSettings { Mode = PaginationMode.NextLink, NextLinkPath = "next", PageSize = 10 });
        Assert.Single(api.Requests);
        Assert.Equal(10, r.Diamonds.Count);
        Assert.Contains("evil.test", r.Error);
    }

    [Fact]
    public async Task Json_that_cannot_be_read_keeps_the_pages_already_received()
    {
        var api = new FakeApiClient((_, n) => n == 1
            ? FakeApiClient.Json(200, Page(0, 10, 1000))
            : FakeApiClient.Text(200, """{"items":[{"id":"S11","id":"S12"}]}""")); // same property twice
        var r = await Fetch(api, new PaginationSettings { Mode = PaginationMode.PageNumber, PageSize = 10 });
        Assert.Equal(10, r.Diamonds.Count);
        Assert.Contains("could not be read", r.Error);
    }

    [Fact]
    public async Task Next_link_keeps_encoding_and_https()
    {
        var api = new FakeApiClient((_, n) =>
        {
            var p = Page(n * 10, 10, 1000);
            p["next"] = n == 1 ? "http://api.test/diamonds?cursor=a%2Bb%20c" : null; // typical behind a TLS proxy
            return FakeApiClient.Json(200, p);
        });
        var r = await Fetch(api, new PaginationSettings { Mode = PaginationMode.NextLink, NextLinkPath = "next", PageSize = 10 });
        Assert.Equal(20, r.Diamonds.Count);
        Assert.Equal("https://api.test/diamonds?cursor=a%2Bb%20c", api.Requests[1].Url);
    }
}

public class UploadRegressionTests
{
    private static Company Company(string? idempotencyHeader = null, int batch = 3) => new()
    {
        Name = "Up Co", Code = "UP",
        PostApi = new ApiEndpointConfig
        {
            EndpointUrl = "https://api.test/upload", HttpMethod = "POST",
            Payload = new PostPayloadSettings
            {
                Mode = PayloadMode.Array, BatchSize = batch, IdempotencyHeaderName = idempotencyHeader,
                RecordResultsPath = "results", RecordIdPath = "id", RecordStatusPath = "status", RecordSuccessValue = "ok"
            },
            Mapping = new MappingProfile { Fields = [new(CanonicalFields.StockNumber, "id", true)] }
        }
    };

    private static List<Diamond> Diamonds(int n) => Enumerable.Range(1, n).Select(i => new Diamond { StockNumber = $"S{i}" }).ToList();

    private static UploadService Service(IApiClient api, TempDir tmp) => new(api, new MappingEngine(), new MemoryHistory(),
        new JsonUploadLedger(tmp.AppPaths()), new JsonUploadSessionStore(tmp.AppPaths()));

    private static ApiResponse Results(int status, params (string Id, string Status)[] rows) => FakeApiClient.Json(status, new JsonObject
    {
        ["results"] = new JsonArray(rows.Select(r => (JsonNode)new JsonObject { ["id"] = r.Id, ["status"] = r.Status }).ToArray())
    });

    [Fact]
    public async Task Cancelling_during_a_request_marks_the_sent_batch_as_not_confirmed()
    {
        using var tmp = new TempDir();
        using var cts = new CancellationTokenSource();
        var api = new FakeApiClient((_, _) => { cts.Cancel(); throw new OperationCanceledException(cts.Token); });
        var svc = Service(api, tmp);
        var co = Company();
        var s = await svc.PrepareAsync(co, Diamonds(5), new UploadOptions());
        await svc.SendAsync(co, s, null, cts.Token);
        Assert.True(s.Cancelled);
        Assert.Equal(3, s.UnknownCount);   // the company may have stored these
        Assert.Equal(2, s.PendingCount);   // never sent
        Assert.False(s.Records[0].CanRetrySafely);
    }

    [Fact]
    public async Task Safe_retry_repeats_the_unconfirmed_batch_with_its_original_idempotency_key()
    {
        using var tmp = new TempDir();
        // Batch 1 (S1-S3): S2 rejected. Batch 2 (S4-S6): connection lost after sending.
        var api = new FakeApiClient((_, n) => n switch
        {
            1 => Results(200, ("S1", "ok"), ("S2", "bad"), ("S3", "ok")),
            2 => ApiResponse.Fail(ApiErrorKind.Network, "reset"),
            _ => Results(200, ("S2", "ok"), ("S4", "ok"), ("S5", "ok"), ("S6", "ok"))
        });
        var svc = Service(api, tmp);
        var co = Company("Idempotency-Key");
        var s = await svc.PrepareAsync(co, Diamonds(6), new UploadOptions());
        await svc.SendAsync(co, s, null, CancellationToken.None);
        var retry = await svc.PrepareRetryAsync(co, s, includeUnconfirmed: false);
        Assert.Equal(4, retry.PendingCount);
        await svc.SendAsync(co, retry, null, CancellationToken.None);
        var keys = api.Requests.Select(r => r.ExtraHeaders["Idempotency-Key"]).ToList();
        Assert.Contains(keys[1], keys.Skip(2));
    }

    [Fact]
    public async Task Record_missing_from_a_partial_answer_is_not_offered_as_safe_retry()
    {
        using var tmp = new TempDir();
        var svc = Service(new FakeApiClient((_, _) => Results(200, ("S1", "ok"), ("S2", "ok"))), tmp);
        var co = Company("Idempotency-Key");
        var s = await svc.PrepareAsync(co, Diamonds(3), new UploadOptions());
        await svc.SendAsync(co, s, null, CancellationToken.None);
        Assert.Equal(UploadRecordStatus.Unknown, s.Records[2].Status);
        Assert.False(s.Records[2].CanRetrySafely); // alone it would get a new key, so the company could not recognise it
    }

    [Fact]
    public async Task Server_error_with_partial_results_leaves_missing_records_unconfirmed()
    {
        using var tmp = new TempDir();
        var svc = Service(new FakeApiClient((_, _) => Results(500, ("S1", "ok"))), tmp);
        var co = Company();
        var s = await svc.PrepareAsync(co, Diamonds(3), new UploadOptions());
        await svc.SendAsync(co, s, null, CancellationToken.None);
        Assert.Equal(UploadRecordStatus.Unknown, s.Records[0].Status); // a server error may undo what it reports
        Assert.Equal(UploadRecordStatus.Unknown, s.Records[1].Status);
        Assert.False(s.Records[1].CanRetrySafely);
    }

    [Fact]
    public async Task Success_status_without_the_success_flag_is_not_confirmed()
    {
        using var tmp = new TempDir();
        var co = Company();
        co.PostApi!.Payload.RecordResultsPath = null;
        co.PostApi.Payload.SuccessFlagPath = "success";
        co.PostApi.Payload.SuccessValue = "true";
        var svc = Service(new FakeApiClient((_, _) => FakeApiClient.Text(200, "<html>gateway page</html>")), tmp);
        var s = await svc.PrepareAsync(co, Diamonds(1), new UploadOptions());
        await svc.SendAsync(co, s, null, CancellationToken.None);
        Assert.Equal(UploadRecordStatus.Unknown, s.Records[0].Status);
    }

    [Fact]
    public async Task Test_mode_parameter_wins_over_a_fixed_parameter_with_the_same_name()
    {
        using var tmp = new TempDir();
        var co = Company();
        co.PostApi!.QueryParameters = [new("dry_run", "false"), new("source", "us")];
        co.PostApi.Payload.TestModeQueryParam = "dry_run";
        co.PostApi.Payload.TestModeQueryValue = "true";
        var api = new FakeApiClient((_, _) => Results(200, ("S1", "ok")));
        var svc = Service(api, tmp);
        var s = await svc.PrepareAsync(co, Diamonds(1), new UploadOptions { TestMode = true });
        await svc.SendAsync(co, s, null, CancellationToken.None);
        Assert.DoesNotContain("dry_run=false", api.Requests[0].Url);
        Assert.Contains("dry_run=true", api.Requests[0].Url);
        Assert.Contains("source=us", api.Requests[0].Url);
    }

    [Fact]
    public async Task Records_prepared_for_one_company_cannot_be_sent_to_another()
    {
        using var tmp = new TempDir();
        var api = new FakeApiClient((_, _) => Results(200, ("S1", "ok")));
        var svc = Service(api, tmp);
        var s = await svc.PrepareAsync(Company(), Diamonds(1), new UploadOptions());
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.SendAsync(Company(), s, null, CancellationToken.None));
        Assert.Empty(api.Requests);
    }

    private sealed class FailingLedger(bool canClaim) : IUploadLedger
    {
        public Task<DateTimeOffset?> FindAcceptedAsync(Guid companyId, string key, string payloadHash, CancellationToken ct = default) => Task.FromResult<DateTimeOffset?>(null);
        public Task<DateTimeOffset?> FindUnconfirmedAsync(Guid companyId, string key, string payloadHash, CancellationToken ct = default) => Task.FromResult<DateTimeOffset?>(null);
        public Task<IReadOnlyList<LedgerClaim>> ClaimAsync(Guid companyId, IReadOnlyList<LedgerClaimRequest> records, CancellationToken ct = default) =>
            canClaim ? Task.FromResult<IReadOnlyList<LedgerClaim>>(records.Select(_ => new LedgerClaim(LedgerClaimResult.Claimed)).ToList()) : throw new IOException("disk full");
        public Task RecordAcceptedAsync(Guid companyId, IEnumerable<(string Key, string PayloadHash)> records, CancellationToken ct = default) => throw new IOException("disk full");
        public Task ReleaseAsync(Guid companyId, IEnumerable<(string Key, string PayloadHash)> records, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task Upload_results_survive_a_ledger_that_cannot_be_written()
    {
        using var tmp = new TempDir();
        var api = new FakeApiClient((_, _) => Results(200, ("S1", "ok"), ("S2", "ok"), ("S3", "ok"), ("S4", "ok")));
        var svc = new UploadService(api, new MappingEngine(), new MemoryHistory(), new FailingLedger(canClaim: true), new JsonUploadSessionStore(tmp.AppPaths()));
        var co = Company();
        var s = await svc.PrepareAsync(co, Diamonds(4), new UploadOptions());
        await svc.SendAsync(co, s, null, CancellationToken.None);
        Assert.Equal(2, api.Requests.Count);
        Assert.Equal(4, s.SuccessCount);
        Assert.Contains("disk full", s.Records[0].Message);
    }
}

public class CsvEncodingRegressionTests
{
    [Fact]
    public async Task Csv_saved_by_excel_in_the_windows_code_page_is_read_correctly()
    {
        using var tmp = new TempDir();
        await File.WriteAllBytesAsync(tmp.File("ansi.csv"), [.. "Stock,Note\r\nS1,Caf"u8, 0xE9, .. "\r\n"u8]);
        var t = await new TableFileService().ReadAsync(tmp.File("ansi.csv"));
        Assert.Equal("Caf\u00E9", t.Rows[0][1]);
    }
}

public class BackupRegressionTests
{
    [Fact]
    public async Task Backup_succeeds_after_an_interrupted_one_and_restore_refreshes_the_ledger()
    {
        using var tmp = new TempDir();
        var paths = tmp.AppPaths();
        var ledger = new JsonUploadLedger(paths);
        var svc = new BackupService(paths, new JsonCompanyRepository(paths, NullLogger<JsonCompanyRepository>.Instance),
            new DpapiSecretStore(paths, new TestProtector(), NullLogger<DpapiSecretStore>.Instance),
            new JsonSettingsStore(paths, NullLogger<JsonSettingsStore>.Instance), new MemoryHistory(), NullLogger<BackupService>.Instance);
        var company = Guid.NewGuid();
        await ledger.RecordAcceptedAsync(company, [("S1", "H1")]);

        var zip = tmp.File("b.zip");
        await File.WriteAllTextAsync(zip + ".tmp", "left over from a crash");
        await svc.CreateBackupAsync(zip, null);

        File.Delete(Path.Combine(paths.HistoryDir, "upload-ledger.json")); // e.g. a new computer
        File.Delete(Path.Combine(paths.HistoryDir, "upload-ledger.json.bak"));
        await ledger.RecordAcceptedAsync(company, [("S2", "H2")]);
        var r = await svc.RestoreAsync(zip, null);
        Assert.True(r.Success, r.Message);
        Assert.NotNull(await ledger.FindAcceptedAsync(company, "S1", "H1")); // from the backup
        Assert.NotNull(await ledger.FindAcceptedAsync(company, "S2", "H2")); // uploaded since: a restore does not undo it
    }
}
