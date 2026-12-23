using System.Diagnostics;
using System.Runtime.InteropServices;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace DiamondApiManager.UiTests;

/// <summary>Launches the published DiamondApiManager.exe and drives it through Windows UI Automation.</summary>
public sealed class AppDriver : IDisposable
{
    public static string? ExePath => Environment.GetEnvironmentVariable("DAM_APP_EXE");
    public static string ScreenshotDir => Environment.GetEnvironmentVariable("DAM_UI_SCREENS") ?? Path.Combine(Path.GetTempPath(), "dam-ui-screens");

    /// <summary>
    /// False on a PC without the setup described at <see cref="WorkflowUiTests"/>: the test then ends early.
    /// On GitHub a missing setup fails the test, because an early end would look like a pass.
    /// </summary>
    public static bool Configured
    {
        get
        {
            var seed = Environment.GetEnvironmentVariable("DAM_SEED_DIR");
            var companies = seed is null ? "" : Path.Combine(seed, "Companies");
            var problem = !File.Exists(ExePath) ? $"DAM_APP_EXE: there is no file '{ExePath}'."
                : !Directory.Exists(companies) || Directory.GetFiles(companies, "*.json").Length < 2 ? $"DAM_SEED_DIR: there are no two companies in '{seed}'."
                : null;
            if (problem is not null && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
                throw new InvalidOperationException("The UI tests cannot run. " + problem);
            return problem is null;
        }
    }

    private readonly UIA3Automation _automation = new();
    public FlaUI.Core.Application App { get; }
    public Window Window { get; }
    public string DataDir { get; }
    private int _shot;
    private readonly string _prefix;

    public AppDriver(string dataDir, string prefix, IDictionary<string, string>? env = null)
    {
        DataDir = dataDir;
        _prefix = prefix;
        var psi = new ProcessStartInfo(ExePath!, $"--data \"{dataDir}\"") { UseShellExecute = false };
        psi.Environment["DIAMONDAPIMANAGER_TEST_AUTOCONFIRM"] = "1";
        foreach (var (k, v) in env ?? new Dictionary<string, string>()) psi.Environment[k] = v;
        App = FlaUI.Core.Application.Launch(psi);
        Window = App.GetMainWindow(_automation, TimeSpan.FromSeconds(60))
                 ?? throw new InvalidOperationException("Main window did not appear.");
        Directory.CreateDirectory(ScreenshotDir);
    }

    public AutomationElement Find(string automationId, int timeoutSeconds = 15)
    {
        var result = Retry.WhileNull(() => Window.FindFirstDescendant(cf => cf.ByAutomationId(automationId)),
            TimeSpan.FromSeconds(timeoutSeconds), TimeSpan.FromMilliseconds(200));
        return result.Result ?? throw new InvalidOperationException($"Element '{automationId}' not found.");
    }

    public void Navigate(string key)
    {
        var item = Find("Nav_" + key).AsListBoxItem();
        item.Select();
        Retry.WhileFalse(() => PageTitle().Length > 0, TimeSpan.FromSeconds(10));
        Thread.Sleep(600);
    }

    public string PageTitle() => Window.FindFirstDescendant(cf => cf.ByAutomationId("PageTitle"))?.Name ?? "";

    public string Banner() => Window.FindFirstDescendant(cf => cf.ByAutomationId("BannerText"))?.Name ?? "";

    public void Click(string automationId) => Find(automationId).AsButton().Invoke();

    /// <summary>Types into a text box (keyboard, so bindings update like a real user) and leaves the field.</summary>
    public void Type(string automationId, string text)
    {
        var box = Find(automationId).AsTextBox();
        box.Focus();
        box.Text = string.Empty;
        box.Enter(text);
        Keyboard.Press(VirtualKeyShort.TAB);
        Thread.Sleep(150);
    }

    public void SelectCombo(string automationId, string itemText)
    {
        var combo = Find(automationId).AsComboBox();
        combo.Select(itemText);
        Retry.WhileFalse(() => combo.SelectedItem?.Name == itemText, TimeSpan.FromSeconds(5));
        Thread.Sleep(300);
    }

    /// <summary>Waits for a real message box, returns its title and text, and presses Yes or No (Windows ids 6 and 7).</summary>
    public string AnswerDialog(bool yes, string screenshot, int seconds = 15)
    {
        var box = Retry.WhileNull(() => Window.ModalWindows.FirstOrDefault(), TimeSpan.FromSeconds(seconds), TimeSpan.FromMilliseconds(200)).Result
                  ?? throw new InvalidOperationException("No dialog appeared. Banner: " + Banner());
        var text = box.Title + "\n" + string.Join("\n", box.FindAllDescendants(cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.Text)).Select(t => t.Name));
        try { Capture.Element(box).ToFile(Path.Combine(ScreenshotDir, $"{_prefix}-{++_shot:00}-{screenshot}.png")); } catch (Exception) { /* evidence only */ }
        var button = box.FindFirstDescendant(cf => cf.ByAutomationId(yes ? "6" : "7")) ?? throw new InvalidOperationException("Button not found in: " + text);
        button.AsButton().Invoke();
        Retry.WhileTrue(() => Window.ModalWindows.Length > 0, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100));
        return text;
    }

    /// <summary>
    /// Turns the real mouse wheel where the pointer is; negative = down. (Not FlaUI's Mouse.Scroll: it converts the number to
    /// uint, and since .NET 9 that makes 0 of a negative one.)
    /// </summary>
    public static void Wheel(int notches)
    {
        mouse_event(0x0800, 0, 0, notches * 120, 0);
        Thread.Sleep(150);
    }

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, int x, int y, int data, nuint extraInfo);

    public bool WaitFor(Func<bool> condition, int seconds = 30) =>
        Retry.WhileFalse(() =>
        {
            try { return condition(); }
            catch (Exception) { return false; }
        }, TimeSpan.FromSeconds(seconds), TimeSpan.FromMilliseconds(300)).Result;

    public string Shot(string name)
    {
        var path = Path.Combine(ScreenshotDir, $"{_prefix}-{++_shot:00}-{name}.png");
        try { Capture.Element(Window).ToFile(path); } catch (Exception) { /* screenshots are evidence only */ }
        return path;
    }

    public void Close()
    {
        try
        {
            Window.Close();
        }
        catch (Exception) { }
        var sw = Stopwatch.StartNew();
        while (!App.HasExited && sw.Elapsed < TimeSpan.FromSeconds(15)) Thread.Sleep(200);
    }

    public void Dispose()
    {
        if (!App.HasExited) { try { App.Kill(); } catch (Exception) { } }
        App.Dispose();
        _automation.Dispose();
    }

    public static string CopySeed(string name)
    {
        // Tests upload the same stock numbers, which Company B refuses as duplicates, so each starts with an empty mock server.
        using (var http = new HttpClient())
            http.PostAsync("http://127.0.0.1:5080/_mock/reset", null).GetAwaiter().GetResult().EnsureSuccessStatusCode();
        var seed = Environment.GetEnvironmentVariable("DAM_SEED_DIR") ?? throw new InvalidOperationException("DAM_SEED_DIR not set");
        var target = Path.Combine(Path.GetTempPath(), "dam-ui", name + "-" + Guid.NewGuid().ToString("N")[..6], "Data");
        foreach (var dir in Directory.GetDirectories(seed, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(seed, target));
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(seed, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(seed, target), true);
        return target;
    }
}
