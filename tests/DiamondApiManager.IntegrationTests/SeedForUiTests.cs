using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Download;
using DiamondApiManager.Application.Upload;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.MockServer;

namespace DiamondApiManager.IntegrationTests;

/// <summary>
/// CI helper (ends early unless DAM_SEED_DIR and DAM_MOCK_URL are set; on GitHub only one of them is an error): fills a data folder with both mock companies,
/// their credentials and some real activity, so the published app can be screenshot-tested with realistic content.
/// </summary>
public class SeedForUiTests
{
    [Fact]
    public async Task Seed_data_folder_for_published_app_checks()
    {
        var dir = Environment.GetEnvironmentVariable("DAM_SEED_DIR");
        var url = Environment.GetEnvironmentVariable("DAM_MOCK_URL");
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(url))
        {
            // The step with all integration tests sets neither. The UI tests fail when their data folder was not filled.
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" && string.IsNullOrWhiteSpace(dir) != string.IsNullOrWhiteSpace(url))
                throw new InvalidOperationException($"Set both DAM_SEED_DIR ('{dir}') and DAM_MOCK_URL ('{url}').");
            return;
        }

        using var host = new AppHost(dir);
        await host.SeedMockCompaniesAsync(url.TrimEnd('/'));
        var a = await host.CompanyAsync(MockCompanies.CompanyAId);
        var b = await host.CompanyAsync(MockCompanies.CompanyBId);

        var download = host.Get<DownloadService>();
        var fromA = await download.FetchAsync(a, new SearchCriteria { CaratMin = 1m }, 120, null, CancellationToken.None);
        Assert.True(fromA.Success, fromA.Error);
        var fromB = await download.FetchAsync(b, new SearchCriteria(), 80, null, CancellationToken.None);
        Assert.True(fromB.Success, fromB.Error);

        // Re-list 20 of Company B's own diamonds (B's default 3% markup applied) – one with bad data so the report shows a rejection.
        var upload = host.Get<UploadService>();
        var toB = fromB.Diamonds.Take(20).ToList();
        toB[3].Color = "Blue";
        var s = await upload.PrepareAsync(b, toB, new UploadOptions { SourceFile = "Re-listing from Mock Company B" });
        await upload.SendAsync(b, s, null, CancellationToken.None);
        Assert.Equal(19, s.SuccessCount);
    }
}
