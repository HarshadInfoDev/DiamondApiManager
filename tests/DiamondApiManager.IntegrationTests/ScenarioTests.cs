using System.Text.Json.Nodes;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Download;
using DiamondApiManager.Application.Files;
using DiamondApiManager.Application.Testing;
using DiamondApiManager.Application.Upload;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Mapping;
using DiamondApiManager.MockServer;

namespace DiamondApiManager.IntegrationTests;

/// <summary>End-to-end business scenarios from the brief, against the local mock company APIs.</summary>
public class ScenarioTests(MockServerFixture mock) : IClassFixture<MockServerFixture>
{
    [Fact]
    public async Task Scenario1_CompanyA_get_apply_5_percent_markup_export_excel()
    {
        using var host = new AppHost();
        await host.SeedMockCompaniesAsync(mock.BaseUrl);
        var companyA = await host.CompanyAsync(MockCompanies.CompanyAId);

        var download = host.Get<DownloadService>();
        var rounds = await download.FetchAsync(companyA, new SearchCriteria { Shape = "Round" }, 20, null, CancellationToken.None);
        Assert.True(rounds.Success, rounds.Error);
        Assert.NotEmpty(rounds.Diamonds);
        Assert.All(rounds.Diamonds, d => Assert.Equal("Round", d.Shape)); // canonical "Round" sent as "RD", "RD" mapped back

        var result = await download.FetchAsync(companyA, new SearchCriteria { CaratMin = 1m }, 60, null, CancellationToken.None);
        Assert.True(result.Success, result.Error);
        Assert.Equal(60, result.Diamonds.Count);
        Assert.True(result.PagesFetched >= 2, "should paginate");
        Assert.Empty(result.Warnings);                 // shape and carat are both supported by Company A
        Assert.All(result.Diamonds, d =>
        {
            Assert.True(d.IsValid, d.ValidationSummary);
            Assert.Contains(d.Shape, new[] { "Round", "Princess", "Oval", "Emerald", "Cushion", "Pear" });
            Assert.True(d.Carat >= 1m);
            Assert.NotNull(d.Length);                  // nested measurements.length
        });

        foreach (var d in result.Diamonds) d.ApplyMarkup(5m, MarkupSource.Common);
        var sample = result.Diamonds[0];
        Assert.Equal(Math.Round(sample.Price!.Value * 1.05m, 2, MidpointRounding.AwayFromZero), sample.FinalPrice);

        var path = Path.Combine(host.DataRoot, "Exports", "scenario1.xlsx");
        var files = host.Get<DiamondFileService>();
        await files.ExportDiamondsAsync(path, result.Diamonds);
        var table = await files.ReadAsync(path);
        Assert.Equal(60, table.Rows.Count);
        var final = table.ColumnIndex(DiamondFileService.FinalPriceHeader);
        var original = table.ColumnIndex(DiamondFileService.OriginalPriceHeader);
        Assert.Equal(sample.FinalPrice, decimal.Parse(table.Rows[0][final]!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(sample.Price, decimal.Parse(table.Rows[0][original]!, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task CompanyB_get_offset_pagination_nested_text_numbers_and_measurement_adapter()
    {
        using var host = new AppHost();
        await host.SeedMockCompaniesAsync(mock.BaseUrl);
        var b = await host.CompanyAsync(MockCompanies.CompanyBId);
        var r = await host.Get<DownloadService>().FetchAsync(b, new SearchCriteria(), 1000, null, CancellationToken.None);
        Assert.True(r.Success, r.Error);
        Assert.Equal(MockApiServer.CompanyBInventory.Count, r.Diamonds.Count);
        Assert.Equal(5, r.PagesFetched); // 180 / 40
        var first = r.Diamonds[0];
        var src = MockApiServer.CompanyBInventory[0];
        Assert.Equal(src["diamond_code"]!.ToString(), first.DiamondCode);
        Assert.Equal(decimal.Parse(src["asking_price"]!["amount"]!.ToString().Replace(",", ""), System.Globalization.CultureInfo.InvariantCulture), first.Price);
        Assert.NotNull(first.Length);
        Assert.NotNull(first.Depth);
        Assert.Contains(first.Availability, new[] { "Available", "Not Available" });
        Assert.Equal(3m, first.MarkupPercent); // company default markup
        Assert.Equal(MarkupSource.CompanyDefault, first.MarkupSource);
    }

    [Fact]
    public async Task Unsupported_filter_for_CompanyB_is_applied_locally()
    {
        using var host = new AppHost();
        await host.SeedMockCompaniesAsync(mock.BaseUrl);
        var b = await host.CompanyAsync(MockCompanies.CompanyBId);
        var r = await host.Get<DownloadService>().FetchAsync(b, new SearchCriteria { Shape = "Oval", PriceMax = 3000m }, 500, null, CancellationToken.None);
        Assert.True(r.Success, r.Error);
        Assert.Contains(r.Warnings, w => w.Contains("Price to"));
        Assert.NotEmpty(r.Diamonds);
        Assert.All(r.Diamonds, d => { Assert.Equal("Oval", d.Shape); Assert.True(d.Price <= 3000m); });
    }

    [Fact]
    public async Task Scenario2_import_excel_map_to_CompanyB_json_upload_and_verify()
    {
        using var host = new AppHost();
        await host.SeedMockCompaniesAsync(mock.BaseUrl);
        var b = await host.CompanyAsync(MockCompanies.CompanyBId);
        var files = host.Get<DiamondFileService>();

        // A spreadsheet with the user's own column names.
        var sheet = new TabularData
        {
            Headers = ["Stock No", "Weight", "Shape", "Colour", "Clarity", "Lab", "Cert No", "Price", "Currency"],
            NumericColumns = [1, 7],
            Rows = Enumerable.Range(1, 12).Select(i => new string?[] { $"XL-{i:D3}-{Guid.NewGuid():N}"[..20], "1.2" + i % 10, "Oval", "F", "VS1", "GIA", $"{1000000 + i}", (2000 + i * 10).ToString(), "USD" }).ToList()
        };
        var path = Path.Combine(host.DataRoot, "Exports", "to-upload.xlsx");
        await files.WriteSheetsAsync(path, [sheet]);

        var table = await files.ReadAsync(path);
        var cols = DiamondFileService.SuggestColumns(table, b.PostApi!.Mapping);
        Assert.All(cols, c => Assert.NotNull(c.CanonicalField)); // all headers recognised
        var import = DiamondFileService.Convert(table, cols, [CanonicalFields.StockNumber, CanonicalFields.Carat], Path.GetFileName(path));
        Assert.Empty(import.FileErrors);
        Assert.Equal(12, import.ValidCount);
        foreach (var d in import.Diamonds) d.ApplyMarkup(2m, MarkupSource.Common);

        var upload = host.Get<UploadService>();
        var session = await upload.PrepareAsync(b, import.Diamonds, new UploadOptions { SourceFile = "to-upload.xlsx" });
        var bodies = upload.BuildRequestBodies(b, session);
        Assert.Equal(12, bodies.Count); // Company B: one record per request
        var preview = JsonNode.Parse(bodies[0])!;
        Assert.Equal("Oval", preview["shape"]!.ToString());
        Assert.IsType<string>(preview["weight"]!.GetValue<string>()); // Company B wants weight as text
        Assert.Equal(import.Diamonds[0].FinalPrice, preview["price"]!["amount"]!.GetValue<decimal>());

        await upload.SendAsync(b, session, null, CancellationToken.None);
        Assert.Equal(12, session.SuccessCount);
        foreach (var d in import.Diamonds)
            Assert.True(mock.Server.State.CompanyBUploads.ContainsKey(d.StockNumber!));
    }

    [Fact]
    public async Task Scenario3_100_records_partial_failure_report_and_safe_retry_only()
    {
        using var host = new AppHost();
        await host.SeedMockCompaniesAsync(mock.BaseUrl);
        var a = await host.CompanyAsync(MockCompanies.CompanyAId);
        var prefix = Guid.NewGuid().ToString("N")[..6];
        var diamonds = Enumerable.Range(1, 100).Select(i => new Diamond
        {
            StockNumber = $"{prefix}-{i:D3}", Shape = "Round", Carat = 1.1m, Price = 3000m + i, Currency = "USD", SourceRow = i + 1
        }).ToList();
        // Every 10th record gets a final price of 0: valid for us, rejected by the company.
        foreach (var d in diamonds.Where((_, idx) => (idx + 1) % 10 == 0)) d.SetManualFinalPrice(0m);

        var upload = host.Get<UploadService>();
        var postsBefore = mock.Server.State.PostRequests;
        var s = await upload.PrepareAsync(a, diamonds, new UploadOptions());
        await upload.SendAsync(a, s, null, CancellationToken.None);
        Assert.Equal(4, mock.Server.State.PostRequests - postsBefore); // 100 records in bulk batches of 25
        Assert.Equal(100, s.Total);
        Assert.Equal(90, s.SuccessCount);
        var rejected = s.Records.Where(r => r.Status == UploadRecordStatus.Failed).ToList();
        Assert.Equal(10, rejected.Count);
        Assert.All(rejected, r => Assert.Contains("price must be greater than 0", r.Message));
        Assert.All(rejected, r => Assert.True(r.CanRetrySafely));

        // Error report
        var files = host.Get<DiamondFileService>();
        var report = Path.Combine(host.DataRoot, "Exports", "upload-report.xlsx");
        await files.ExportUploadReportAsync(report, s);
        var summary = await files.ReadAsync(report); // first sheet = summary
        Assert.Contains(summary.Rows, r => r[0] == "Rejected / invalid" && r[1] == "10");
        Assert.Contains(summary.Rows, r => r[0] == "Uploaded" && r[1] == "90");

        // Retry only the safely retryable (rejected) records after fixing them; accepted ones are never resent.
        foreach (var r in rejected) r.Diamond!.SetManualFinalPrice(2500m);
        var retry = await upload.PrepareRetryAsync(a, s, includeUnconfirmed: false);
        Assert.Equal(10, retry.Total);
        var postsBeforeRetry = mock.Server.State.PostRequests;
        await upload.SendAsync(a, retry, null, CancellationToken.None);
        Assert.Equal(10, retry.SuccessCount);
        Assert.Equal(1, mock.Server.State.PostRequests - postsBeforeRetry);

        // Uploading the same file again: every record is recognised as already uploaded.
        var again = await upload.PrepareAsync(a, diamonds, new UploadOptions());
        Assert.Equal(100, again.SkippedCount);
    }

    [Fact]
    public async Task Scenario4_restart_preserves_companies_mappings_settings_and_credentials()
    {
        var root = Path.Combine(Path.GetTempPath(), "dam-it", "restart-" + Guid.NewGuid().ToString("N"));
        using (var first = new AppHost(root))
        {
            await first.SeedMockCompaniesAsync(mock.BaseUrl);
            var settings = first.Get<ISettingsStore>();
            var s = settings.Current;
            s.Theme = "Dark";
            s.LastCommonMarkupPercent = 6.25m;
            s.SavedSearches.Add(new SavedSearch { Name = "Big rounds", Criteria = new SearchCriteria { Shape = "Round", CaratMin = 2m } });
            await settings.SaveAsync(s);
        }

        using var second = new AppHost(root);
        var companies = await second.Get<ICompanyRepository>().GetAllAsync();
        Assert.Equal(2, companies.Count);
        var a = companies.Single(c => c.Id == MockCompanies.CompanyAId);
        Assert.Equal(MockCompanies.CompanyA(mock.BaseUrl).GetApi!.Mapping.Fields.Count, a.GetApi!.Mapping.Fields.Count);
        Assert.Equal("RD", a.GetApi.Mapping.Fields.Single(f => f.CanonicalField == CanonicalFields.Shape).ValueMap.Keys.First());
        Assert.Equal("Dark", second.Get<ISettingsStore>().Current.Theme);
        Assert.Equal(6.25m, second.Get<ISettingsStore>().Current.LastCommonMarkupPercent);
        Assert.Equal("Big rounds", second.Get<ISettingsStore>().Current.SavedSearches.Single().Name);
        // Credentials decrypt after restart and still work.
        var r = await second.Get<DownloadService>().FetchAsync(a, new SearchCriteria(), 5, null, CancellationToken.None);
        Assert.True(r.Success, r.Error);
        try { Directory.Delete(root, true); } catch (IOException) { }
    }

    [Fact]
    public async Task Test_post_uses_test_mode_and_stores_nothing()
    {
        using var host = new AppHost();
        await host.SeedMockCompaniesAsync(mock.BaseUrl);
        var tests = host.Get<ConnectionTestService>();
        var a = await host.CompanyAsync(MockCompanies.CompanyAId);
        var sample = ConnectionTestService.SampleDiamond();
        sample.StockNumber = "TEST-" + Guid.NewGuid().ToString("N")[..8];
        var outcome = await tests.TestPostAsync(a, sample, CancellationToken.None);
        Assert.True(outcome.Success, outcome.Message);
        Assert.False(mock.Server.State.CompanyAUploads.ContainsKey(sample.StockNumber));

        var b = await host.CompanyAsync(MockCompanies.CompanyBId);
        sample.StockNumber = "TEST-" + Guid.NewGuid().ToString("N")[..8];
        var outcomeB = await tests.TestPostAsync(b, sample, CancellationToken.None);
        Assert.True(outcomeB.Success, outcomeB.Message);
        Assert.False(mock.Server.State.CompanyBUploads.ContainsKey(sample.StockNumber));

        b.PostApi!.Payload.TestModeQueryParam = null;
        var refused = await tests.TestPostAsync(b, sample, CancellationToken.None);
        Assert.False(refused.Success);
        Assert.Contains("not allowed", refused.Message);
    }

    [Fact]
    public async Task Connection_auth_and_get_tests_report_success()
    {
        using var host = new AppHost();
        await host.SeedMockCompaniesAsync(mock.BaseUrl);
        var tests = host.Get<ConnectionTestService>();
        foreach (var id in new[] { MockCompanies.CompanyAId, MockCompanies.CompanyBId })
        {
            var c = await host.CompanyAsync(id);
            Assert.True((await tests.TestConnectionAsync(c, ApiDirection.Get, CancellationToken.None)).Success);
            var auth = await tests.TestAuthenticationAsync(c, ApiDirection.Get, CancellationToken.None);
            Assert.True(auth.Success, auth.Message);
            var get = await tests.TestGetAsync(c, CancellationToken.None);
            Assert.True(get.Success, get.Message);
            Assert.Equal(5, get.Sample!.Count);
        }
    }
}
