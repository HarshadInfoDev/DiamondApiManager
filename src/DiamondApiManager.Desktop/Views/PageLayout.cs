using System.Windows.Controls;

namespace DiamondApiManager.Desktop.Views;

internal static class PageLayout
{
    /// <summary>
    /// Makes a page as tall as the space it has, but never so small that a star row gets less than its MinHeight: then the
    /// page scrolls. (Inside a ScrollViewer star rows would otherwise be as tall as their content, e.g. a table with all its rows.)
    /// </summary>
    public static void FillOrScroll(ScrollViewer viewer, Grid page)
    {
        page.Height = 600; // until the space is known
        page.LayoutUpdated += (_, _) =>
        {
            if (!page.IsVisible || viewer.ActualHeight <= 0) return;
            var needed = page.RowDefinitions.Sum(r => r.Height.IsStar ? r.MinHeight : r.ActualHeight);
            var height = Math.Max(viewer.ActualHeight, needed);
            if (Math.Abs(page.Height - height) > 0.5) page.Height = height;
        };
    }
}
