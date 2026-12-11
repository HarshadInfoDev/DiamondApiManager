using FlaUI.Core.AutomationElements;

namespace DiamondApiManager.UiTests;

/// <summary>
/// End-to-end tests through the real user interface of the published EXE (Windows UI Automation).
/// Requires DAM_APP_EXE, DAM_SEED_DIR (data folder seeded with the two mock companies) and a running mock server.
/// Skipped automatically when those are not provided (e.g. on developer machines without the setup).
/// </summary>
public class WorkflowUiTests
{
    private static bool Configured => File.Exists(AppDriver.ExePath) && Directory.Exists(Environment.GetEnvironmentVariable("DAM_SEED_DIR"));

    [Fact]
    public void First_run_shows_welcome_and_every_page_opens()
    {
        if (!Configured) return;
        var data = Path.Combine(Path.GetTempPath(), "dam-ui", "firstrun-" + Guid.NewGuid().ToString("N")[..6], "Data");
        using var app = new AppDriver(data, "firstrun");
        Assert.Equal("Dashboard", app.PageTitle());
        Assert.NotNull(app.Find("Dashboard_AddFirstCompany"));
        app.Shot("dashboard-welcome");
        foreach (var key in new[] { "companies", "api", "download", "upload", "mapping", "history", "reports", "backup", "settings", "about" })
        {
            app.Navigate(key);
            Assert.False(string.IsNullOrEmpty(app.PageTitle()));
        }
        Assert.True(Directory.Exists(Path.Combine(data, "Companies")), "first run creates the data folders");
        app.Close();
    }

    [Fact]
    public void Business_workflow_add_company_download_markup_export_upload_and_restart()
    {
        if (!Configured) return;
        var data = AppDriver.CopySeed("workflow");
        var exports = Path.Combine(Path.GetDirectoryName(data)!, "Exports");
        string exportedFile;

        using (var app = new AppDriver(data, "workflow", new Dictionary<string, string> { ["DIAMONDAPIMANAGER_TEST_SAVE_FOLDER"] = exports }))
        {
            // Dashboard shows the seeded companies and activity.
            Assert.Equal("2", app.Find("Kpi_TotalCompanies").Name);
            app.Shot("dashboard");

            // --- Company management: add a company through the form ---
            app.Navigate("companies");
            app.Click("Companies_Add");
            app.Type("Company_Name", "Royal Gems Trading");
            app.Type("Company_Code", "ROYAL");
            app.Type("Company_DefaultMarkup", "4");
            app.Shot("company-form");
            app.Click("Company_Save");
            Assert.True(app.WaitFor(() => app.Banner().Contains("was added")), "save banner: " + app.Banner());
            Assert.Equal(3, app.Find("Companies_Grid").AsGrid().RowCount);
            app.Shot("companies");

            // Duplicate code is refused with a clear message.
            app.Click("Companies_Add");
            app.Type("Company_Name", "Duplicate");
            app.Type("Company_Code", "ROYAL");
            app.Click("Company_Save");
            Assert.True(app.WaitFor(() => app.Find("Company_Error").Name.Contains("already uses the code")));

            // --- API configuration page shows the stored (masked) credential ---
            app.Navigate("api");
            app.SelectCombo("Api_Company", "Mock Company A (Brilliance Gems)");
            app.Shot("api-config");
            app.Click("Api_TestGet");
            Assert.True(app.WaitFor(() => app.Find("Api_TestMessage").Name.Contains("Received 5 sample diamond"), 45), app.Find("Api_TestMessage").Name);
            app.Shot("api-test-get");

            // --- Download from Company A, apply 5% markup, export to Excel ---
            app.Navigate("download");
            app.SelectCombo("Download_Company", "Mock Company A (Brilliance Gems)");
            app.Type("Download_Count", "60");
            app.Type("Filter_CaratMin", "1");
            app.Click("Download_Fetch");
            Assert.True(app.WaitFor(() => app.Find("Download_Summary").Name.StartsWith("60 diamonds"), 60), app.Banner());
            Assert.Contains("Downloaded 60 diamonds", app.Banner());
            app.Type("Margin_Percent", "5");
            app.Click("Margin_Apply");
            Assert.True(app.WaitFor(() => app.Banner().Contains("5% markup applied to 60")), app.Banner());
            Assert.Contains("profit margin 4.76%", app.Find("Margin_Summary").Name);
            app.Shot("download-markup");
            app.Click("Download_ExportExcel");
            Assert.True(app.WaitFor(() => app.Banner().Contains("Exported 60 diamonds")), app.Banner());
            exportedFile = Directory.GetFiles(exports, "MOCK-A-*.xlsx").Single();

            // --- Upload the exported file to Company B ---
            app.Navigate("upload");
            app.SelectCombo("Upload_Company", "Mock Company B (Starlight Diamonds)");
            app.Close();
        }

        // Relaunch with the exported file pre-selected for the open-file dialog (UI automation cannot drive the OS dialog reliably).
        using (var app = new AppDriver(data, "upload", new Dictionary<string, string>
               {
                   ["DIAMONDAPIMANAGER_TEST_OPEN_FILE"] = exportedFile,
                   ["DIAMONDAPIMANAGER_TEST_SAVE_FOLDER"] = exports
               }))
        {
            // --- Restart persistence: company added in the previous session is still there ---
            app.Navigate("companies");
            Assert.Equal(3, app.Find("Companies_Grid").AsGrid().RowCount);

            app.Navigate("upload");
            app.SelectCombo("Upload_Company", "Mock Company B (Starlight Diamonds)");
            app.Click("Upload_Browse");
            Assert.True(app.WaitFor(() => app.Banner().Contains("Read 60 rows")), app.Banner());
            app.Shot("upload-columns");
            app.Click("Upload_ConfirmColumns");
            Assert.True(app.WaitFor(() => app.Find("Upload_ReadyCount").Name == "60", 30), app.Banner());
            Assert.Contains("diamond_code", app.Find("Upload_JsonPreview").AsTextBox().Text);
            app.Shot("upload-review");
            app.Click("Upload_Send");
            Assert.True(app.WaitFor(() => app.Find("Upload_ResultSuccess", 5).Name == "60", 90), app.Banner());
            Assert.Contains("60 uploaded", app.Banner());
            app.Shot("upload-results");
            app.Click("Upload_ExportReport");
            Assert.True(app.WaitFor(() => app.Banner().Contains("Report saved")), app.Banner());

            // --- History shows the upload with credentials masked ---
            app.Navigate("history");
            Assert.True(app.WaitFor(() => app.Find("History_Grid").AsGrid().RowCount > 0));
            app.Shot("history");

            // --- Dashboard reflects the new upload ---
            app.Navigate("dashboard");
            Assert.True(app.WaitFor(() => int.Parse(app.Find("Kpi_Uploaded").Name.Replace(",", "")) >= 60 + 19));
            app.Shot("dashboard-after");
            app.Close();
        }

        Assert.Single(Directory.GetFiles(exports, "upload-MOCK-B-*.xlsx"));
    }
}
