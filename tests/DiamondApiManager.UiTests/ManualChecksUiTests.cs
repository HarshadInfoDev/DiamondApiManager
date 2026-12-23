using System.Drawing;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Definitions;

namespace DiamondApiManager.UiTests;

/// <summary>
/// The checks a person would otherwise do by hand on a Windows PC: stopping an upload midway, restoring a backup while a
/// file is locked, and display scaling above 100%. Same setup as <see cref="WorkflowUiTests"/>.
/// </summary>
public class ManualChecksUiTests
{
    private const string CompanyA = "Mock Company A (Brilliance Gems)";
    private const string CompanyB = "Mock Company B (Starlight Diamonds)";
    private const string Pending = "Ready / not sent yet";

    // ------------------------------------------------------------------ helpers

    private static Dictionary<string, string> RealDialogs(string? openFile = null, string? saveFolder = null)
    {
        var env = new Dictionary<string, string> { ["DIAMONDAPIMANAGER_TEST_AUTOCONFIRM"] = "0" };
        if (openFile is not null) env["DIAMONDAPIMANAGER_TEST_OPEN_FILE"] = openFile;
        if (saveFolder is not null) env["DIAMONDAPIMANAGER_TEST_SAVE_FOLDER"] = saveFolder;
        return env;
    }

    private static string CompanyFile(string data, string name) =>
        Directory.GetFiles(Path.Combine(data, "Companies"), "*.json").Single(f => File.ReadAllText(f).Contains(name));

    private static void EditUploadApi(string companyFile, Action<JsonNode> edit)
    {
        var json = JsonNode.Parse(File.ReadAllText(companyFile))!;
        edit(json["postApi"]!);
        File.WriteAllText(companyFile, json.ToJsonString());
        File.Delete(companyFile + ".bak");
    }

    /// <summary>A file with this many diamonds that no other test uses: STOP-01, STOP-02, …</summary>
    private static string DiamondFile(string data, int count)
    {
        var path = Path.Combine(Path.GetDirectoryName(data)!, "diamonds.csv");
        File.WriteAllLines(path, Enumerable.Range(1, count)
            .Select(i => $"STOP-{i:00},{1 + i / 100.0:0.00},Round,G,VS1,Excellent,GIA,{7000000 + i},{5000 + i},USD")
            .Prepend("Stock Number,Carat,Shape,Color,Clarity,Cut,Lab,Certificate Number,Price,Currency"));
        return path;
    }

    private static async Task<(int Posts, int StoredByB)> MockStateAsync()
    {
        using var http = new HttpClient();
        var state = JsonNode.Parse(await http.GetStringAsync("http://127.0.0.1:5080/_mock/state"))!;
        return ((int)state["postRequests"]!, (int)state["companyBUploads"]!);
    }

    private static AutomationElement? ButtonNamed(AutomationElement within, string name) =>
        within.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByName(name)));

    private static void ClickNamed(AppDriver app, string name)
    {
        Assert.True(app.WaitFor(() => ButtonNamed(app.Window, name) is not null, 15), $"No button '{name}'. Banner: {app.Banner()}");
        ButtonNamed(app.Window, name)!.AsButton().Invoke();
    }

    private static void OpenFile(AppDriver app, int rows)
    {
        app.Click("Upload_Browse");
        Assert.True(app.WaitFor(() => app.Banner().Contains($"Read {rows} rows")), app.Banner());
        app.Click("Upload_ConfirmColumns");
    }

    private static void ExpectReview(AppDriver app, int ready, int skipped)
    {
        Assert.True(app.WaitFor(() => app.Find("Upload_ReadyCount", 5).Name == $"{ready}" && app.Find("Upload_SkippedCount", 5).Name == $"{skipped}"),
            $"expected {ready} ready and {skipped} skipped, banner: {app.Banner()}");
    }

    private static string[] RowTexts(AppDriver app, string grid) =>
        app.Find(grid).FindAllDescendants(cf => cf.ByControlType(ControlType.DataItem))
            .Select(row => string.Join(" | ", row.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(t => t.Name))).ToArray();

    // ------------------------------------------------------------------ 1. stop an upload midway

    [Fact]
    public async Task Stop_while_the_company_does_not_answer()
    {
        if (!AppDriver.Configured) return;
        const int count = 4;
        var data = AppDriver.CopySeed("stop-silent");
        var file = DiamondFile(data, count);
        var companyB = CompanyFile(data, CompanyB);
        EditUploadApi(companyB, api =>
        {
            api["timeoutSeconds"] = 60;
            api["headers"]!.AsArray().Add(new JsonObject { ["key"] = "X-Mock-Scenario", ["value"] = "timeout" });
        });

        using (var app = new AppDriver(data, "stop-silent-1", RealDialogs(file)))
        {
            app.Navigate("upload");
            app.SelectCombo("Upload_Company", CompanyB);
            OpenFile(app, count);
            ExpectReview(app, ready: count, skipped: 0);
            app.Click("Upload_Send");
            Assert.Contains($"Send {count} diamonds", app.AnswerDialog(yes: true, "confirm"));
            var sending = System.Diagnostics.Stopwatch.StartNew();
            while ((await MockStateAsync()).Posts == 0 && sending.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(200);
            Thread.Sleep(1000);
            app.Shot("sending");
            ClickNamed(app, "Stop");

            Assert.True(app.WaitFor(() => app.Banner().Contains("(cancelled)"), 15), app.Banner());
            Assert.True(sending.Elapsed < TimeSpan.FromSeconds(45), "it waited for the timeout instead of stopping");
            app.Shot("stopped");
            Assert.Contains("0 uploaded, 0 rejected/invalid, 1 not confirmed, 3 not sent (cancelled)", app.Banner());
            var rows = RowTexts(app, "Upload_ResultGrid");
            Assert.Equal(count, rows.Length);
            Assert.Contains("STOP-01", rows[0]);
            Assert.Contains("Not confirmed", rows[0]);
            Assert.All(rows[1..], r => Assert.Contains(Pending, r));
            await Task.Delay(3000); // nothing may be sent after Stop
            Assert.Equal(1, (await MockStateAsync()).Posts);
            app.Close();
        }

        // The company answers again. After a restart only the three diamonds that never left are offered.
        EditUploadApi(companyB, api =>
        {
            var headers = api["headers"]!.AsArray();
            headers.Remove(headers.Single(h => (string?)h!["key"] == "X-Mock-Scenario"));
        });
        using (var app = new AppDriver(data, "stop-silent-2", RealDialogs(file)))
        {
            app.Navigate("upload");
            app.SelectCombo("Upload_Company", CompanyB);
            OpenFile(app, count);
            ExpectReview(app, ready: 3, skipped: 1);
            Assert.Contains("1 of these were never confirmed", app.Banner());
            app.Shot("after-restart");
            app.Click("Upload_Send");
            Assert.Contains("Send 3 diamonds", app.AnswerDialog(yes: true, "confirm"));
            Assert.True(app.WaitFor(() => app.Find("Upload_ResultSuccess", 5).Name == "3", 60), app.Banner());
            Assert.Contains("0 rejected/invalid", app.Banner()); // the mock company refuses duplicates
            app.Shot("rest-uploaded");
            app.Close();
        }
        Assert.Equal((4, 3), await MockStateAsync()); // the silent one and three new ones; the silent one was never stored
    }

    [Fact]
    public async Task Stop_midway_and_send_the_rest_later_without_duplicates()
    {
        if (!AppDriver.Configured) return;
        const int count = 6;
        var data = AppDriver.CopySeed("stop-midway");
        var file = DiamondFile(data, count);
        using var proxy = new HoldingProxy(holdAnswer: 3);
        EditUploadApi(CompanyFile(data, CompanyB), api =>
        {
            api["timeoutSeconds"] = 60;
            api["endpointUrl"] = ((string)api["endpointUrl"]!).Replace("http://127.0.0.1:5080", proxy.BaseUrl);
        });

        using (var app = new AppDriver(data, "stop-midway-1", RealDialogs(file)))
        {
            app.Navigate("upload");
            app.SelectCombo("Upload_Company", CompanyB);
            OpenFile(app, count);
            ExpectReview(app, ready: count, skipped: 0);
            app.Click("Upload_Send");
            app.AnswerDialog(yes: true, "confirm");
            Assert.True(app.WaitFor(() => proxy.Holding, 30), app.Banner());
            Thread.Sleep(500);
            app.Shot("third-in-flight");
            ClickNamed(app, "Stop");
            Assert.True(app.WaitFor(() => app.Banner().Contains("(cancelled)"), 15), app.Banner());
            app.Shot("stopped");
            Assert.Contains("2 uploaded, 0 rejected/invalid, 1 not confirmed, 3 not sent (cancelled)", app.Banner());
            var rows = RowTexts(app, "Upload_ResultGrid");
            Assert.All(rows[..2], r => Assert.Contains("Uploaded", r));
            Assert.Contains("Not confirmed", rows[2]);
            Assert.All(rows[3..], r => Assert.Contains(Pending, r));
            await Task.Delay(2000);
            Assert.Equal((3, 3), await MockStateAsync());

            // Choosing the same file again at once must not offer what was sent.
            ClickNamed(app, "Start a new upload");
            OpenFile(app, count);
            ExpectReview(app, ready: 3, skipped: 3);
            app.Close();
        }

        using (var app = new AppDriver(data, "stop-midway-2", RealDialogs(file)))
        {
            app.Navigate("upload");
            app.SelectCombo("Upload_Company", CompanyB);
            OpenFile(app, count);
            ExpectReview(app, ready: 3, skipped: 3);
            Assert.Contains("1 of these were never confirmed", app.Banner());
            app.Shot("after-restart");
            app.Click("Upload_Send");
            Assert.Contains("Send 3 diamonds", app.AnswerDialog(yes: true, "confirm"));
            Assert.True(app.WaitFor(() => app.Find("Upload_ResultSuccess", 5).Name == "3", 60), app.Banner());
            Assert.Contains("0 rejected/invalid", app.Banner());
            app.Shot("rest-uploaded");
            app.Close();
        }
        Assert.Equal((count, count), await MockStateAsync()); // every diamond arrived, and none was sent twice
        Assert.Equal(Enumerable.Range(1, count).Select(i => $"STOP-{i:00}"), proxy.Received);
    }

    // ------------------------------------------------------------------ 2. restore while a file is locked

    /// <summary>Every file a restore may touch, with a hash of its bytes.</summary>
    private static string[] Fingerprint(string data) =>
        new[] { "Companies", "Settings", "History", "Templates" }.Select(d => Path.Combine(data, d)).Where(Directory.Exists)
            .SelectMany(d => Directory.GetFiles(d, "*", SearchOption.AllDirectories))
            .Where(f => !f.EndsWith(".lock")) // empty marker file
            .Order(StringComparer.Ordinal)
            .Select(f => $"{Path.GetRelativePath(data, f)} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))}").ToArray();

    /// <summary>Answers the application's own password window (made-up password, only for this test's backup file).</summary>
    private static void AnswerPassword(AppDriver app, string title, string password, string screenshot)
    {
        Window? box = null;
        Assert.True(app.WaitFor(() => (box = app.Window.ModalWindows.FirstOrDefault(w => w.Title == title)) is not null, 15), $"No window '{title}'. Banner: {app.Banner()}");
        foreach (var id in new[] { "PasswordFirst", "PasswordSecond" })
            if (box!.FindFirstDescendant(cf => cf.ByAutomationId(id)) is { } field) field.AsTextBox().Text = password;
        app.Shot(screenshot);
        ButtonNamed(box!, "OK")!.AsButton().Invoke();
        Assert.True(app.WaitFor(() => app.Window.ModalWindows.All(w => w.Title != title), 10), "the password was not accepted");
    }

    private static string Restore(AppDriver app, string password, string screenshot)
    {
        app.Click("Backup_Restore");
        AnswerPassword(app, "Backup password", password, screenshot + "-password");
        Assert.Contains("Restoring replaces", app.AnswerDialog(yes: true, screenshot + "-question"));
        Assert.True(app.WaitFor(() => app.Banner().Length > 0, 60), "no result was shown: " + app.Banner());
        app.Shot(screenshot);
        return app.Banner();
    }

    private static string[] CompanyNames(AppDriver app)
    {
        app.Navigate("companies");
        Assert.True(app.WaitFor(() => app.Find("Companies_Grid").AsGrid().RowCount == 2, 15), app.Banner());
        return RowTexts(app, "Companies_Grid");
    }

    [Fact]
    public void Restore_with_a_locked_file_changes_nothing_and_works_after_the_lock_is_gone()
    {
        if (!AppDriver.Configured) return;
        const string newName = "Renamed After The Backup";
        const string password = "ui-test-backup-only";
        var data = AppDriver.CopySeed("restore-locked");
        var companyB = CompanyFile(data, CompanyB);
        var backups = Path.Combine(Path.GetDirectoryName(data)!, "MyBackups");

        using (var app = new AppDriver(data, "restore-1", RealDialogs(saveFolder: backups)))
        {
            app.Navigate("backup");
            app.Click("Backup_Create");
            AnswerPassword(app, "Protect credentials", password, "backup-password");
            Assert.True(app.WaitFor(() => app.Banner().Contains("Backup saved")), app.Banner());
            app.Shot("backup-saved");
            app.Close();
        }
        var backup = Directory.GetFiles(backups, "*.zip").Single();

        using (var app = new AppDriver(data, "restore-2", RealDialogs(backup)))
        {
            app.Navigate("companies");
            app.Find("Companies_Grid").FindFirstDescendant(cf => cf.ByControlType(ControlType.Text).And(cf.ByName(CompanyB)))!.Click();
            Assert.True(app.WaitFor(() => app.Find("Company_Name").AsTextBox().Text == CompanyB, 10), "company not selected");
            app.Type("Company_Name", newName);
            app.Click("Company_Save");
            Assert.True(app.WaitFor(() => app.Banner().Contains("was saved")), app.Banner());
            app.Shot("renamed");
            Assert.Contains(newName, File.ReadAllText(companyB));

            app.Navigate("backup");
            var before = Fingerprint(data);
            var ledger = Path.Combine(data, "History", "upload-ledger.json");
            var history = Directory.GetFiles(Path.Combine(data, "History"), "api-history-*.jsonl").First();
            // Read: others may look but not change (antivirus, Excel, a backup tool). None: nobody else may even look.
            (string File, FileShare Share, string Name)[] locks =
            [
                (companyB, FileShare.None, "company"),
                (companyB, FileShare.Read, "company-readable"),
                (ledger, FileShare.None, "ledger"),
                (ledger, FileShare.Read, "ledger-readable"),
                (history, FileShare.None, "history"),
                (history, FileShare.Read, "history-readable"),
                (Path.Combine(data, "Settings", "secrets.dat"), FileShare.Read, "credentials-readable")
            ];
            foreach (var (file, share, name) in locks)
            {
                string banner;
                using (File.Open(file, FileMode.Open, FileAccess.Read, share)) banner = Restore(app, password, "locked-" + name);
                Assert.DoesNotContain("Restored", banner);
                Assert.Contains(Path.GetFileName(file), banner); // the message names the file
                if (share == FileShare.Read) Assert.Contains("put back as it was before", banner);
                else
                {
                    Assert.Contains("Nothing was changed", banner);
                    Assert.Contains("another program is using it", banner);
                    Assert.DoesNotContain("process cannot access", banner); // Windows' own wording
                }
                Assert.Equal(before, Fingerprint(data));
                Assert.False(File.Exists(Path.Combine(data, ".restore", "journal.json")), name);
            }
            Assert.Contains(CompanyNames(app), r => r.Contains(newName));
            app.Shot("still-the-new-name");

            app.Navigate("backup");
            var result = Restore(app, password, "restored");
            Assert.Contains("Restored 2 companies", result);
            Assert.Contains("Credentials were restored", result);
            var names = CompanyNames(app);
            Assert.DoesNotContain("was saved", app.Banner()); // the message about the renamed company is no longer true
            Assert.Contains(names, r => r.Contains(CompanyB));
            Assert.DoesNotContain(names, r => r.Contains(newName));
            app.Shot("old-name-is-back");
            Assert.DoesNotContain(newName, File.ReadAllText(companyB));
            app.Close();
        }

        using (var app = new AppDriver(data, "restore-3", RealDialogs()))
        {
            Assert.Contains(CompanyNames(app), r => r.Contains(CompanyB));
            app.Shot("after-restart");
            app.Close();
        }
        // No half-written data is left behind. (An unfinished safety copy may stay in Backups; the application never reads it.)
        Assert.DoesNotContain(Directory.GetFiles(data, "*.tmp", SearchOption.AllDirectories), f => Path.GetFileName(Path.GetDirectoryName(f)) != "Backups");
    }

    // ------------------------------------------------------------------ 3. display scaling

    /// <summary>A full HD screen. Windows itself decides which scales it offers there: 100% to 175%, so 200% cannot be set.</summary>
    private static DisplaySize ScreenFor(int percent, List<string> notes)
    {
        var screen = new DisplaySize(1920, 1080);
        var offered = DisplayScale.Offered();
        notes.Add($"screen 1920x1080: Windows offers {offered.Min}% to {offered.Max}%, in use {offered.Current}%");
        if (offered.Max >= percent) return screen;
        screen.Dispose();
        throw new InvalidOperationException($"{percent}% is not available on this machine: {notes[^1]}");
    }

    private static void WriteNotes(string name, IEnumerable<string> lines)
    {
        Directory.CreateDirectory(AppDriver.ScreenshotDir);
        File.WriteAllLines(Path.Combine(AppDriver.ScreenshotDir, name + ".txt"), lines);
    }

    private static string Describe(AppDriver app)
    {
        var dpi = DisplayScale.WindowDpi(app.Window.Properties.NativeWindowHandle.Value);
        var box = app.Window.BoundingRectangle;
        return $"window dpi {dpi} ({dpi * 100 / 96}%), system dpi {DisplayScale.SystemDpi}, {app.Window.Patterns.Window.Pattern.WindowVisualState.Value}, " +
               $"window {box} = {box.Width * 96 / dpi}x{box.Height * 96 / dpi} units, work area {DisplayScale.WorkArea()}";
    }

    /// <summary>A window that is not maximised must lie on the screen; a maximised one hangs over by its invisible border.</summary>
    private static bool FitsScreen(AppDriver app)
    {
        var work = DisplayScale.WorkArea();
        work.Inflate(24, 24);
        return work.Contains(app.Window.BoundingRectangle);
    }

    [Theory]
    [InlineData(125)]
    [InlineData(150)]
    [InlineData(175)]
    public void Every_page_is_usable_with_display_scaling(int percent)
    {
        if (!AppDriver.Configured || !DisplayScale.Allowed) return;
        var notes = new List<string>();
        var problems = new List<string>();
        try
        {
            using var screen = ScreenFor(percent, notes);
            using var scale = new DisplayScale(percent);
            var data = AppDriver.CopySeed($"scale-{percent}");
            using var app = new AppDriver(data, $"scale-{percent}", new Dictionary<string, string> { ["DIAMONDAPIMANAGER_TEST_OPEN_FILE"] = DiamondFile(data, 5) });
            Thread.Sleep(1500);
            notes.Add("at start: " + Describe(app));
            Assert.Equal(percent * 96 / 100, DisplayScale.WindowDpi(app.Window.Properties.NativeWindowHandle.Value)); // really scaled
            if (!FitsScreen(app)) problems.Add("the window opens partly off the screen: " + Describe(app));
            try { Capture.Screen().ToFile(Path.Combine(AppDriver.ScreenshotDir, $"scale-{percent}-00-whole-screen.png")); } catch (Exception) { /* evidence only */ }

            PageChecks.WalkAllPages(app, problems);

            // The smallest window: it must still fit on the screen.
            app.Window.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Normal);
            app.Window.Patterns.Transform.Pattern.Resize(300, 300);
            Thread.Sleep(700);
            notes.Add("smallest: " + Describe(app));
            var smallest = app.Window.BoundingRectangle;
            var work = DisplayScale.WorkArea();
            if (smallest.Width > work.Width + 2 || smallest.Height > work.Height + 2) problems.Add("the smallest window is larger than the screen: " + Describe(app));
            var visible = DisplayScale.VisibleBounds(app.Window.Properties.NativeWindowHandle.Value);
            if (visible.Left < work.Left - 2 || visible.Top < work.Top - 2 || visible.Right > work.Right + 2 || visible.Bottom > work.Bottom + 2)
                problems.Add($"the smallest window is partly off the screen or behind the taskbar: {visible}, work area {work}");
            app.Shot("smallest-window");
            app.Close();
        }
        finally { WriteNotes($"scale-{percent}-notes", notes.Append("").Append($"{problems.Count} problems").Concat(problems)); }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void Changing_the_scale_while_the_application_is_open()
    {
        if (!AppDriver.Configured || !DisplayScale.Allowed) return;
        var notes = new List<string>();
        var problems = new List<string>();
        try
        {
            using var screen = ScreenFor(175, notes);
            using var restore = new DisplayScale(100);
            using var app = new AppDriver(AppDriver.CopySeed("scale-live"), "scale-live");
            app.Navigate("companies");
            foreach (var percent in new[] { 100, 150, 175, 100 })
            {
                DisplayScale.Set(percent);
                Thread.Sleep(1500);
                notes.Add($"{percent}%: {Describe(app)}");
                Assert.Equal(percent * 96 / 100, DisplayScale.WindowDpi(app.Window.Properties.NativeWindowHandle.Value));
                app.Shot($"{percent}");
                if (!FitsScreen(app)) problems.Add($"{percent}%: the window does not fit on the screen: {Describe(app)}");
                PageChecks.CompanyNames(app, problems);
            }
            app.Close();
        }
        finally { WriteNotes("scale-live-notes", notes.Append("").Concat(problems)); }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    // ------------------------------------------------------------------ small windows

    /// <summary>
    /// The smallest window, a small laptop and the default size, at 100%. A full HD screen at 175% or a 1366x768 laptop at
    /// 125% leaves about the same room as the first two. The last one uses the dark theme.
    /// </summary>
    [Theory]
    [InlineData(1000, 640, "Light")]
    [InlineData(1024, 768, "Light")]
    [InlineData(1440, 860, "Dark")]
    public void Every_page_is_usable_at_this_window_size(int width, int height, string theme)
    {
        if (!AppDriver.Configured) return;
        var problems = new List<string>();
        using var screen = new DisplaySize(1920, 1080);
        var data = AppDriver.CopySeed($"size-{width}");
        var settings = Path.Combine(data, "Settings", "settings.json");
        var json = File.Exists(settings) ? JsonNode.Parse(File.ReadAllText(settings))! : new JsonObject();
        json["theme"] = theme;
        File.WriteAllText(settings, json.ToJsonString());
        using var app = new AppDriver(data, $"size-{width}", new Dictionary<string, string> { ["DIAMONDAPIMANAGER_TEST_OPEN_FILE"] = DiamondFile(data, 5) });
        app.Window.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Normal);
        app.Window.Patterns.Transform.Pattern.Move(0, 0);
        app.Window.Patterns.Transform.Pattern.Resize(width, height);
        Thread.Sleep(700);
        Assert.Equal((width, height), (app.Window.BoundingRectangle.Width, app.Window.BoundingRectangle.Height));
        try { PageChecks.WalkAllPages(app, problems); }
        finally { WriteNotes($"size-{width}-notes", problems); }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
        app.Close();
    }

    /// <summary>With the pointer over a table the wheel moves the table, and at its end the page.</summary>
    [Fact]
    public void The_mouse_wheel_over_a_table_reaches_the_bottom_of_the_page()
    {
        if (!AppDriver.Configured) return;
        using var screen = new DisplaySize(1920, 1080);
        using var app = new AppDriver(AppDriver.CopySeed("wheel"), "wheel");
        app.Window.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Normal);
        app.Window.Patterns.Transform.Pattern.Move(0, 0);
        app.Window.Patterns.Transform.Pattern.Resize(1000, 640);
        app.Window.SetForeground();
        app.Navigate("history");
        var table = app.Find("History_Grid");
        Assert.True(app.WaitFor(() => table.AsGrid().RowCount > 10), "too few rows to scroll");
        var page = table.Parent;
        while (page is not null && !page.Patterns.Scroll.IsSupported) page = page.Parent;
        Assert.NotNull(page);

        // How far down, in percent; an area without anything to scroll is at both ends.
        static double At(AutomationElement area, double whenFixed) =>
            area.Patterns.Scroll.Pattern is var s && s.VerticallyScrollable.Value ? s.VerticalScrollPercent.Value : whenFixed;
        void Turn(int notches)
        {
            var shown = Rectangle.Intersect(table.BoundingRectangle, page.BoundingRectangle);
            Assert.True(shown.Height > 10, $"the table is out of sight: {table.BoundingRectangle} in {page.BoundingRectangle}");
            FlaUI.Core.Input.Mouse.Position = new Point(shown.Left + shown.Width / 2, shown.Top + shown.Height / 2);
            Thread.Sleep(50);
            AppDriver.Wheel(notches);
        }

        Assert.True(page.Patterns.Scroll.Pattern.VerticallyScrollable.Value, "the page has nothing to scroll");
        Turn(-1);
        Assert.True(At(table, 0) > 0, "the wheel did not move the table");
        Assert.Equal(0, At(page, 100), 1);
        for (var i = 0; i < 300 && At(page, 100) < 99; i++) Turn(-1);
        app.Shot("bottom");
        Assert.True(At(table, 100) > 99, $"the page moved before the table was at its end: {At(table, 100)}%");
        Assert.True(At(page, 100) >= 99, $"the page stopped at {At(page, 100)}%");

        Turn(1);
        Assert.True(At(table, 100) < 99, "the wheel did not move the table back");
        Assert.True(At(page, 0) >= 99, "the page moved although the table could");
        for (var i = 0; i < 300 && At(page, 0) > 1; i++) Turn(1);
        app.Shot("top");
        Assert.True(At(table, 0) < 1 && At(page, 0) < 1, $"table at {At(table, 0)}%, page at {At(page, 0)}%");
        app.Close();
    }
}
