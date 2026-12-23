using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;

namespace DiamondApiManager.UiTests;

/// <summary>Looks at every page the way a person does: is each button, box, table and name visible, or can it be scrolled to?</summary>
internal static class PageChecks
{
    private const string CompanyA = "Mock Company A (Brilliance Gems)";
    private const string CompanyB = "Mock Company B (Starlight Diamonds)";

    /// <summary>The buttons, boxes and tabs of the open page. Lists and tables scroll on their own and are left out.</summary>
    private static IEnumerable<AutomationElement> Controls(AutomationElement parent)
    {
        foreach (var child in parent.FindAllChildren())
        {
            switch (child.ControlType)
            {
                case ControlType.ScrollBar or ControlType.TitleBar or ControlType.MenuBar or ControlType.Thumb or ControlType.DataGrid or ControlType.List or ControlType.Text:
                    break;
                case ControlType.Button or ControlType.ComboBox or ControlType.Edit or ControlType.CheckBox or ControlType.RadioButton:
                    yield return child;
                    break;
                case ControlType.TabItem:
                    yield return child;
                    foreach (var c in Controls(child)) yield return c;
                    break;
                default:
                    foreach (var c in Controls(child)) yield return c;
                    break;
            }
        }
    }

    /// <summary>Which of the element's sides a person can not see or click (empty = everything is visible).</summary>
    private static string Hidden(AppDriver app, AutomationElement element)
    {
        var box = element.BoundingRectangle;
        if (box.Width < 6 || box.Height < 6) return "no room";
        var points = new Dictionary<string, Point>
        {
            ["left"] = new(box.Left + Math.Max(3, box.Width / (element.ControlType == ControlType.Edit ? 4 : 12)), box.Top + box.Height / 2), // a search box starts with an icon
            ["right"] = new(box.Right - Math.Max(3, box.Width / 12), box.Top + box.Height / 2)
        };
        if (element.ControlType != ControlType.Edit) // a tall text box may continue below
        {
            points["top"] = new(box.Left + box.Width / 2, box.Top + 3);
            points["bottom"] = new(box.Left + box.Width / 2, box.Bottom - 4);
        }
        return string.Join("+", points.Where(p => !Hits(app, element, p.Value)).Select(p => p.Key));
    }

    private static bool Hits(AppDriver app, AutomationElement element, Point point)
    {
        try
        {
            var hit = app.Window.Automation.FromPoint(point);
            for (var up = 0; hit is not null && up < 5; up++, hit = hit.Parent)
                if (hit.Equals(element)) return true;
        }
        catch (Exception) { /* outside of every window */ }
        return false;
    }

    /// <summary>Scrolls like a person would until the element is visible. Returns what stays hidden.</summary>
    private static string HiddenAfterScrolling(AppDriver app, AutomationElement element)
    {
        var hidden = Hidden(app, element);
        if (hidden.Length == 0) return "";
        try { element.Focus(); Thread.Sleep(80); } catch (Exception) { /* disabled */ }
        if ((hidden = Hidden(app, element)).Length == 0) return "";
        for (var up = element.Parent; up is not null && !up.Equals(app.Window); up = up.Parent)
        {
            if (!up.Patterns.Scroll.IsSupported || !up.Patterns.Scroll.Pattern.VerticallyScrollable.Value) continue;
            for (var percent = 0; percent <= 100; percent += 10)
            {
                up.Patterns.Scroll.Pattern.SetScrollPercent(-1, percent);
                Thread.Sleep(60);
                var now = Hidden(app, element);
                if (now.Length == 0) return "";
                if (now.Length < hidden.Length) hidden = now;
            }
        }
        return hidden;
    }

    private static void Page(AppDriver app, string page, List<string> problems)
    {
        var window = app.Window.BoundingRectangle;
        FlaUI.Core.Input.Mouse.Position = new Point(window.Left + 300, window.Top + 14); // on the title bar, so that no tooltip covers the page
        Thread.Sleep(600);
        app.Shot(page);
        var seen = 0;
        foreach (var control in Controls(app.Window).ToList())
        {
            seen++;
            var hidden = HiddenAfterScrolling(app, control);
            if (hidden.Length == 0) continue;
            var name = $"{control.ControlType} '{control.Name}' {control.Properties.AutomationId.ValueOrDefault}".Trim();
            problems.Add($"{page}: {name} hidden: {hidden}, {control.BoundingRectangle} in window {app.Window.BoundingRectangle}");
        }
        if (seen == 0) problems.Add($"{page}: nothing found to check");
    }

    public static void CompanyNames(AppDriver app, List<string> problems)
    {
        foreach (var name in new[] { CompanyA, CompanyB })
        {
            var text = app.Find("Companies_Grid").FindFirstDescendant(cf => cf.ByControlType(ControlType.Text).And(cf.ByName(name)));
            if (text is null) problems.Add($"companies: '{name}' is not on the page");
            else if (HiddenAfterScrolling(app, text) is { Length: > 0 } hidden) problems.Add($"companies: '{name}' hidden: {hidden}, {text.BoundingRectangle}");
        }
    }

    private static void Texts(AppDriver app, string page, List<string> problems, params string[] texts)
    {
        foreach (var name in texts)
        {
            var found = app.Window.FindAllDescendants(cf => cf.ByControlType(ControlType.Text).And(cf.ByName(name)));
            if (!found.Any(t => HiddenAfterScrolling(app, t).Length == 0)) problems.Add($"{page}: text '{name}' cannot be seen ({found.Length} found)");
        }
    }

    /// <summary>At least this many rows of a table must be visible at once, after scrolling the page if needed.</summary>
    private static void Rows(AppDriver app, string grid, string page, List<string> problems, int atLeast = 2)
    {
        var table = app.Find(grid);
        var rows = table.FindAllDescendants(cf => cf.ByControlType(ControlType.DataItem));
        var best = 0;
        void Count() => best = Math.Max(best, rows.Take(6).Count(r => r.BoundingRectangle is { Height: > 6 } b
            && new[] { b.Top + 4, b.Bottom - 5 }.All(y => Hits(app, r, new Point(b.Left + 30, y)))));
        Count();
        for (var up = table.Parent; best < atLeast && up is not null && !up.Equals(app.Window); up = up.Parent)
        {
            if (!up.Patterns.Scroll.IsSupported || !up.Patterns.Scroll.Pattern.VerticallyScrollable.Value) continue;
            for (var percent = 0; percent <= 100 && best < atLeast; percent += 10)
            {
                up.Patterns.Scroll.Pattern.SetScrollPercent(-1, percent);
                Thread.Sleep(60);
                Count();
            }
        }
        app.Shot(page + "-rows");
        if (best < atLeast) problems.Add($"{page}: only {best} rows of the table are visible ({rows.Length} rows, table {table.BoundingRectangle})");
    }

    private static void Choose(AppDriver app, string combo, string item)
    {
        app.SelectCombo(combo, item);
        app.Find(combo).AsComboBox().Collapse(); // a person's click closes the list
        Thread.Sleep(300);
    }

    /// <summary>Opens all 11 pages with real content and notes every control, table and name that cannot be seen or reached.</summary>
    public static void WalkAllPages(AppDriver app, List<string> problems)
    {
        foreach (var key in new[] { "dashboard", "companies", "api", "download", "upload", "mapping", "history", "reports", "backup", "settings", "about" })
            if (HiddenAfterScrolling(app, app.Find("Nav_" + key)) is { Length: > 0 } hidden) problems.Add($"menu entry {key} hidden: {hidden}");

        app.Navigate("dashboard");
        Page(app, "dashboard", problems);

        app.Navigate("companies");
        CompanyNames(app, problems);
        app.Find("Companies_Grid").FindFirstDescendant(cf => cf.ByControlType(ControlType.Text).And(cf.ByName(CompanyB)))!.Click();
        Assert.True(app.WaitFor(() => app.Find("Company_Name").AsTextBox().Text == CompanyB, 10), "company not selected");
        Page(app, "companies", problems);
        foreach (var name in new[] { "Favourite", "API setup", "Mapping", "History" })
            foreach (var button in app.Find("Companies_Grid").FindAllDescendants(cf => cf.ByControlType(ControlType.Button).And(cf.ByName(name))))
                if (HiddenAfterScrolling(app, button) is { Length: > 0 } hidden) problems.Add($"companies: row button '{name}' hidden: {hidden}, {button.BoundingRectangle}");

        app.Navigate("api");
        Choose(app, "Api_Company", CompanyA);
        Page(app, "api-token", problems);
        Choose(app, "Api_Company", CompanyB);
        Page(app, "api-download", problems);
        app.Find("Api_TabPost").AsTabItem().Select();
        Page(app, "api-upload", problems);

        app.Navigate("download");
        Choose(app, "Download_Company", CompanyA);
        app.Type("Download_Count", "60");
        app.Click("Download_Fetch");
        Assert.True(app.WaitFor(() => app.Find("Download_Summary", 5).Name.StartsWith("60 diamonds"), 60), app.Banner());
        Page(app, "download", problems);
        Rows(app, "Download_Grid", "download", problems, atLeast: 3);

        app.Navigate("upload");
        Choose(app, "Upload_Company", CompanyB);
        Page(app, "upload-1-choose", problems);
        app.Click("Upload_Browse");
        Assert.True(app.WaitFor(() => app.Banner().Contains("Read 5 rows")), app.Banner());
        Page(app, "upload-2-columns", problems);
        Rows(app, "Upload_ColumnGrid", "upload-2-columns", problems);
        app.Click("Upload_ConfirmColumns");
        Assert.True(app.WaitFor(() => app.Find("Upload_ReadyCount", 5).Name == "5"), app.Banner());
        Page(app, "upload-3-check", problems);
        Rows(app, "Upload_ReviewGrid", "upload-3-check", problems);
        app.Click("Upload_Send");
        Assert.True(app.WaitFor(() => app.Find("Upload_ResultSuccess", 5).Name == "5", 60), app.Banner());
        Page(app, "upload-4-results", problems);
        Rows(app, "Upload_ResultGrid", "upload-4-results", problems);

        app.Navigate("mapping");
        Choose(app, "Mapping_Company", CompanyB);
        Page(app, "mapping-download", problems);
        Rows(app, "Mapping_Grid", "mapping-download", problems);
        app.Find("Mapping_Post").Patterns.SelectionItem.Pattern.Select();
        Page(app, "mapping-upload", problems);

        app.Navigate("history");
        Assert.True(app.WaitFor(() => app.Find("History_Grid").AsGrid().RowCount > 0));
        Page(app, "history", problems);
        Rows(app, "History_Grid", "history", problems, atLeast: 3);
        Texts(app, "history", problems, "POST request");
        if (app.Find("History_Request").BoundingRectangle is { Height: < 60 } request) problems.Add($"history: the request box is too low: {request}");

        app.Navigate("reports");
        Assert.True(app.WaitFor(() => app.Find("Reports_Export", 5) is not null, 15), "no report is open");
        Page(app, "reports", problems);
        Texts(app, "reports", problems, "STOP-01", "Accepted.");
        Rows(app, "Reports_Sessions", "reports", problems);

        foreach (var key in new[] { "backup", "settings", "about" })
        {
            app.Navigate(key);
            Page(app, key, problems);
        }
    }
}
