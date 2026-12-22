using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;

namespace DiamondApiManager.UiTests;

/// <summary>The Companies page must show every company name, and keep every button reachable, at any window size.</summary>
public class CompaniesLayoutUiTests
{
    private const string CompanyA = "Mock Company A (Brilliance Gems)";
    private const string CompanyB = "Mock Company B (Starlight Diamonds)";
    private const string LongName = "Shree Ganesh International Diamond Exports and Trading Private Limited";

    /// <summary>From the smallest window the application allows to a full HD screen; 1440x860 is the default size.</summary>
    private static readonly (int Width, int Height)[] Sizes =
        [(1000, 640), (1024, 768), (1280, 720), (1366, 768), (1440, 860), (1600, 900), (1920, 1040)];

    private static bool Configured => File.Exists(AppDriver.ExePath) && Directory.Exists(Environment.GetEnvironmentVariable("DAM_SEED_DIR"));

    private static void Resize(AppDriver app, int width, int height)
    {
        app.Window.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Normal);
        var transform = app.Window.Patterns.Transform.Pattern;
        transform.Move(0, 0);
        transform.Resize(width, height);
        Thread.Sleep(700);
    }

    private static Rectangle Box(AutomationElement element) => element.BoundingRectangle;

    /// <summary>The visible part of an element is at least this wide, and all of it lies inside the container's left and right edges.</summary>
    private static bool Shown(AutomationElement element, Rectangle inside, int minWidth) =>
        Box(element) is { Height: >= 10 } box && box.Width >= minWidth && box.Left >= inside.Left - 1 && box.Right <= inside.Right + 1;

    private static AutomationElement[] Buttons(AutomationElement grid, string name) =>
        grid.FindAllDescendants(cf => cf.ByControlType(ControlType.Button).And(cf.ByName(name)));

    private static void AddCompany(AppDriver app, string name, string code)
    {
        app.Click("Companies_Add");
        app.Type("Company_Name", name);
        app.Type("Company_Code", code);
        app.Click("Company_Save");
        Assert.True(app.WaitFor(() => app.Banner().Contains("was added")), app.Banner());
    }

    [Fact]
    public void Company_names_and_buttons_are_visible_at_every_window_size()
    {
        if (!Configured) return;
        using var screen = new DisplaySize(1920, 1080);
        using var app = new AppDriver(AppDriver.CopySeed("layout"), "layout");
        app.Navigate("companies");
        AddCompany(app, LongName, "SHREE");
        var problems = new List<string>();

        foreach (var (width, height) in Sizes)
        {
            Resize(app, width, height);
            var size = $"{width}x{height}";
            var window = Box(app.Window);
            if (Math.Abs(window.Width - width) > 2 || Math.Abs(window.Height - height) > 2)
            {
                problems.Add($"{size}: the window is {window.Width}x{window.Height} on a {DisplaySize.Current} screen");
                continue;
            }
            app.Shot(size);

            var grid = app.Find("Companies_Grid");
            var gridBox = Box(grid);
            foreach (var name in new[] { CompanyA, CompanyB, LongName })
            {
                var text = grid.FindFirstDescendant(cf => cf.ByControlType(ControlType.Text).And(cf.ByName(name)));
                if (text is null) problems.Add($"{size}: '{name}' is not on the page");
                else if (!Shown(text, gridBox, 150)) problems.Add($"{size}: '{name}' is cut off: {Box(text)} in {gridBox}");
            }
            foreach (var name in new[] { "API setup", "Mapping", "History" })
            {
                var buttons = Buttons(grid, name);
                if (buttons.Length != 3) problems.Add($"{size}: {buttons.Length} '{name}' buttons for 3 companies");
                problems.AddRange(buttons.Where(b => !Shown(b, gridBox, 45)).Select(b => $"{size}: '{name}' is cut off: {Box(b)} in {gridBox}"));
            }

            // The details of the selected company stay open while resizing, and its last button can be reached.
            Assert.Equal(LongName, app.Find("Company_Name").AsTextBox().Text);
            var delete = app.Find("Company_Delete");
            delete.Focus();
            Thread.Sleep(200);
            if (Box(delete) is var box && (box.Height < 20 || box.Right > window.Right || box.Bottom > window.Bottom))
                problems.Add($"{size}: 'Delete' cannot be reached: {box} in {window}");
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
        app.Close();
    }

    [Theory]
    [InlineData(1024, 768)]
    [InlineData(1440, 860)]
    [InlineData(1920, 1040)]
    public void Search_favourite_and_row_buttons_work(int width, int height)
    {
        if (!Configured) return;
        using var screen = new DisplaySize(1920, 1080);
        using var app = new AppDriver(AppDriver.CopySeed("layout-use"), $"layout-use-{width}");
        app.Navigate("companies");
        Resize(app, width, height);

        app.Type("Companies_Search", "Starlight");
        Assert.True(app.WaitFor(() => app.Find("Companies_Grid").AsGrid().RowCount == 1, 10));
        app.Type("Companies_Search", " ");
        Assert.True(app.WaitFor(() => app.Find("Companies_Grid").AsGrid().RowCount == 2, 10));

        // Company B becomes a favourite and moves to the top.
        int Top(string name) => Box(app.Find("Companies_Grid").FindFirstDescendant(cf => cf.ByControlType(ControlType.Text).And(cf.ByName(name)))!).Top;
        Assert.True(Top(CompanyA) < Top(CompanyB));
        var star = app.Find("Companies_Grid").FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
            .Where(b => Box(b).Width is > 0 and < 45).OrderBy(b => Box(b).Top).Last();
        star.Click();
        Assert.True(app.WaitFor(() => Top(CompanyB) < Top(CompanyA), 10));
        app.Shot("favourite");

        // A real mouse click selects the row first; the button must still get the click, for the right company.
        foreach (var (button, page, combo) in new[] { ("API setup", "API Configuration", "Api_Company"), ("Mapping", "Field Mapping", "Mapping_Company"), ("History", "API History", "") })
        {
            Buttons(app.Find("Companies_Grid"), button).OrderBy(b => Box(b).Top).Last().Click();
            Assert.True(app.WaitFor(() => app.PageTitle() == page, 10), $"{button} opened '{app.PageTitle()}'");
            if (combo.Length > 0) Assert.Equal(CompanyA, app.Find(combo).AsComboBox().SelectedItem?.Name);
            app.Navigate("companies");
        }
        app.Close();
    }
}
