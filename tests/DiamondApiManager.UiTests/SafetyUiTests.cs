using System.Text.Json.Nodes;
using FlaUI.Core.AutomationElements;

namespace DiamondApiManager.UiTests;

/// <summary>
/// Drives the safety features through the published EXE with its real message boxes (no automatic confirmation).
/// Same setup as <see cref="WorkflowUiTests"/>.
/// </summary>
public class SafetyUiTests
{
    private const string CompanyA = "Mock Company A (Brilliance Gems)";
    private const string CompanyB = "Mock Company B (Starlight Diamonds)";

    private static bool Configured => File.Exists(AppDriver.ExePath) && Directory.Exists(Environment.GetEnvironmentVariable("DAM_SEED_DIR"));

    private static Dictionary<string, string> RealDialogs(string? openFile = null)
    {
        var env = new Dictionary<string, string> { ["DIAMONDAPIMANAGER_TEST_AUTOCONFIRM"] = "0" };
        if (openFile is not null) env["DIAMONDAPIMANAGER_TEST_OPEN_FILE"] = openFile;
        return env;
    }

    private static string CompanyFile(string data, string name) =>
        Directory.GetFiles(Path.Combine(data, "Companies"), "*.json").Single(f => File.ReadAllText(f).Contains(name));

    private static void EditCompany(string file, Action<JsonNode> edit)
    {
        var json = JsonNode.Parse(File.ReadAllText(file))!;
        edit(json);
        File.WriteAllText(file, json.ToJsonString());
        File.Delete(file + ".bak");
    }

    private static async Task<int> PostsReceivedAsync()
    {
        using var http = new HttpClient();
        var state = JsonNode.Parse(await http.GetStringAsync("http://127.0.0.1:5080/_mock/state"))!;
        return (int)state["postRequests"]!;
    }

    private static void OpenFileForCompanyB(AppDriver app)
    {
        app.Navigate("upload");
        app.SelectCombo("Upload_Company", CompanyB);
        app.Click("Upload_Browse");
        Assert.True(app.WaitFor(() => app.Banner().Contains("Read 5 rows")), app.Banner());
        app.Click("Upload_ConfirmColumns");
    }

    [Fact]
    public async Task Lost_answer_is_shown_as_not_confirmed_and_never_sent_again_silently()
    {
        if (!Configured) return;
        using (var http = new HttpClient()) // other tests upload the same stock numbers, which Company B refuses as duplicates
            (await http.PostAsync("http://127.0.0.1:5080/_mock/reset", null)).EnsureSuccessStatusCode();
        var data = AppDriver.CopySeed("lost-answer");
        var exports = Path.Combine(Path.GetDirectoryName(data)!, "Exports");

        // Five real diamonds from Company A as the file to upload.
        using (var app = new AppDriver(data, "lost-0", new Dictionary<string, string> { ["DIAMONDAPIMANAGER_TEST_SAVE_FOLDER"] = exports }))
        {
            app.Navigate("download");
            app.SelectCombo("Download_Company", CompanyA);
            app.Type("Download_Count", "5");
            app.Click("Download_Fetch");
            Assert.True(app.WaitFor(() => app.Find("Download_Summary").Name.StartsWith("5 diamonds"), 60), app.Banner());
            app.Click("Download_ExportExcel");
            Assert.True(app.WaitFor(() => app.Banner().Contains("Exported 5 diamonds")), app.Banner());
            app.Close();
        }
        var file = Directory.GetFiles(exports, "MOCK-A-*.xlsx").Single();

        // Company B receives the request but never answers.
        var companyB = CompanyFile(data, CompanyB);
        EditCompany(companyB, c =>
        {
            c["postApi"]!["timeoutSeconds"] = 3;
            c["postApi"]!["headers"]!.AsArray().Add(new JsonObject { ["key"] = "X-Mock-Scenario", ["value"] = "timeout" });
        });
        using (var app = new AppDriver(data, "lost-1", RealDialogs(file)))
        {
            OpenFileForCompanyB(app);
            Assert.True(app.WaitFor(() => app.Find("Upload_ReadyCount").Name == "5", 30), app.Banner());
            app.Click("Upload_Send");
            Assert.Contains("Send 5 diamonds", app.AnswerDialog(yes: true, "confirm-upload"));
            Assert.True(app.WaitFor(() => app.Find("Upload_ResultUnknown", 5).Name == "5", 90), app.Banner());
            Assert.Equal("0", app.Find("Upload_ResultSuccess").Name);
            Assert.Contains("5 not confirmed", app.Banner());
            app.Shot("not-confirmed");

            // Leaving the page and coming back must keep the result.
            app.Navigate("dashboard");
            app.Navigate("upload");
            Thread.Sleep(1500);
            Assert.Equal("5", app.Find("Upload_ResultUnknown").Name);
            app.Shot("still-not-confirmed");
            app.Close();
        }

        // The company answers again. After a restart the same file must not go out by itself.
        EditCompany(companyB, c =>
        {
            c["postApi"]!["timeoutSeconds"] = 30;
            var headers = c["postApi"]!["headers"]!.AsArray();
            headers.Remove(headers.Single(h => (string?)h!["key"] == "X-Mock-Scenario"));
        });
        var before = await PostsReceivedAsync();
        using (var app = new AppDriver(data, "lost-2", RealDialogs(file)))
        {
            OpenFileForCompanyB(app);
            Assert.True(app.WaitFor(() => app.Find("Upload_SkippedCount").Name == "5", 30), app.Banner());
            Assert.Equal("0", app.Find("Upload_ReadyCount").Name);
            Assert.Contains("never confirmed", app.Banner());
            app.Shot("skipped-with-warning");

            app.Find("Upload_AllowResend").AsCheckBox().Toggle();
            Assert.True(app.WaitFor(() => app.Find("Upload_ReadyCount").Name == "5", 30), app.Banner());
            app.Click("Upload_Send");
            Assert.Contains("there twice", app.AnswerDialog(yes: false, "resend-warning"));
            Thread.Sleep(1000);
            Assert.Equal(before, await PostsReceivedAsync());

            app.Click("Upload_Send");
            app.AnswerDialog(yes: true, "resend-warning-again");
            Assert.True(app.WaitFor(() => app.Find("Upload_ResultSuccess", 5).Name == "5", 90), app.Banner());
            Assert.True(await PostsReceivedAsync() > before);
            app.Shot("uploaded");
            app.Close();
        }
    }

    [Fact]
    public void Credentials_over_http_need_permission()
    {
        if (!Configured) return;
        var data = AppDriver.CopySeed("http");
        var companyA = CompanyFile(data, CompanyA);
        using var app = new AppDriver(data, "http", RealDialogs());
        app.Navigate("api");
        app.SelectCombo("Api_Company", CompanyA);
        app.Type("Endpoint_Url", "http://192.0.2.10/company-a/api/v1/diamonds"); // reserved test address, nothing is contacted

        app.Click("Api_Save");
        var text = app.AnswerDialog(yes: false, "http-question");
        Assert.Contains("not encrypted", text);
        Assert.Contains("http://192.0.2.10", text);
        Assert.True(app.WaitFor(() => app.Banner().Contains("Not saved")), app.Banner());
        Assert.DoesNotContain("192.0.2.10", File.ReadAllText(companyA));
        app.Shot("http-not-saved");

        app.Click("Api_Save");
        app.AnswerDialog(yes: true, "http-question-again");
        Assert.True(app.WaitFor(() => File.ReadAllText(companyA).Contains("192.0.2.10")), app.Banner());
        app.Shot("http-allowed");
        app.Close();
    }

    [Fact]
    public void A_locked_company_file_is_reported_and_not_replaced()
    {
        if (!Configured) return;
        var data = AppDriver.CopySeed("locked");
        var companyA = CompanyFile(data, CompanyA);
        var original = File.ReadAllText(companyA);
        File.WriteAllText(companyA + ".bak", original.Replace("Brilliance", "OLD COPY"));
        // The company files are read once, at start, so the lock has to be there first.
        var locked = File.Open(companyA, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            using var app = new AppDriver(data, "locked", RealDialogs());
            Assert.True(app.WaitFor(() => app.Banner().Contains("another program is using it"), 30), "banner: " + app.Banner());
            app.Shot("locked-file");

            locked.Dispose();
            app.Navigate("companies");
            Assert.True(app.WaitFor(() => app.Find("Companies_Grid").AsGrid().RowCount == 2), app.Banner());
            app.Shot("after-unlock");
            app.Close();
        }
        finally { locked.Dispose(); }
        Assert.Equal(original, File.ReadAllText(companyA));
    }
}
