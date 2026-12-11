using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DiamondApiManager.Desktop.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace DiamondApiManager.Desktop.Services;

/// <summary>
/// Started with <c>--smoke-test result.json</c>: opens every page, renders it, saves a screenshot of each
/// next to the result file and exits with code 0 (all pages OK) or 1. Used to verify the published EXE
/// on a machine without .NET installed. Ordinary users never see this.
/// </summary>
public static class SmokeTest
{
    public static void Run(Window window, string resultFile, IServiceProvider services) =>
        window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () =>
        {
            var errors = new List<string>();
            var visited = new List<string>();
            var screens = Path.Combine(Path.GetDirectoryName(resultFile)!, "screens");
            Directory.CreateDirectory(screens);
            try
            {
                var shell = services.GetRequiredService<MainViewModel>();
                var i = 0;
                foreach (var item in shell.NavItems.ToList())
                {
                    try
                    {
                        await shell.VisitAsync(item);
                        await Settle(window);
                        Capture(window, Path.Combine(screens, $"{++i:00}-{item.Key}.png"));
                        if (LargestScrollable(window) is { } sv)
                        {
                            sv.ScrollToEnd();
                            await Settle(window);
                            Capture(window, Path.Combine(screens, $"{i:00}-{item.Key}-scrolled.png"));
                            sv.ScrollToHome();
                        }
                        visited.Add(item.Key);
                        if (shell.CurrentPage?.BannerKind == BannerKind.Error && shell.CurrentPage.BannerText is { } b)
                            errors.Add($"{item.Key}: error banner shown: {b}");
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"{item.Key}: {ex.GetType().Name}: {ex.Message}");
                    }
                }

                // Dark theme check
                var theme = services.GetRequiredService<ThemeService>();
                var before = theme.Current;
                theme.Apply("Dark");
                await shell.VisitAsync(shell.NavItems[0]);
                await Settle(window);
                Capture(window, Path.Combine(screens, $"{++i:00}-dashboard-dark.png"));
                theme.Apply(before);
            }
            catch (Exception ex)
            {
                errors.Add("Smoke test failed: " + ex);
            }

            var dash = services.GetRequiredService<DashboardViewModel>();
            var result = new
            {
                dashboard = new { dash.TotalCompanies, dash.TotalDownloaded, dash.SuccessfulUploads, dash.FailedUploads, health = dash.Health.Count, recentErrors = dash.RecentErrors.Count },
                success = errors.Count == 0,
                version = AppInfo.Version,
                runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                processPath = Environment.ProcessPath,
                pages = visited,
                errors
            };
            File.WriteAllText(resultFile, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            System.Windows.Application.Current.Shutdown(errors.Count == 0 ? 0 : 1);
        }));

    private static System.Windows.Controls.ScrollViewer? LargestScrollable(DependencyObject root)
    {
        System.Windows.Controls.ScrollViewer? best = null;
        var stack = new Stack<DependencyObject>([root]);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            if (d is System.Windows.Controls.ScrollViewer sv && sv.ScrollableHeight > 20 && sv.ActualHeight > 250
                && (best is null || sv.ActualHeight * sv.ActualWidth > best.ActualHeight * best.ActualWidth)
                && sv.TemplatedParent is not System.Windows.Controls.DataGrid and not System.Windows.Controls.TextBox and not System.Windows.Controls.ListBox)
                best = sv;
            for (var c = 0; c < VisualTreeHelper.GetChildrenCount(d); c++) stack.Push(VisualTreeHelper.GetChild(d, c));
        }
        return best;
    }

    private static async Task Settle(Window window)
    {
        for (var n = 0; n < 3; n++)
        {
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await Task.Delay(250);
        }
        window.UpdateLayout();
    }

    private static void Capture(Window window, string path)
    {
        var content = (FrameworkElement)window.Content;
        var dpi = VisualTreeHelper.GetDpi(window);
        var width = (int)Math.Ceiling(content.ActualWidth * dpi.DpiScaleX);
        var height = (int)Math.Ceiling(content.ActualHeight * dpi.DpiScaleY);
        if (width <= 0 || height <= 0) return;
        var bmp = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var ctx = visual.RenderOpen())
        {
            ctx.DrawRectangle(window.Background, null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
            ctx.DrawRectangle(new VisualBrush(content), null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
        }
        bmp.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }
}
