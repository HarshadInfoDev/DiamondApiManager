using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DiamondApiManager.Desktop.Views;

internal static class PageLayout
{
    /// <summary>
    /// Makes a page as tall as the space it has, but never so small that a star row gets less than its MinHeight: then the
    /// page scrolls. (Inside a ScrollViewer star rows would otherwise be as tall as their content, e.g. a table with all its rows.)
    /// </summary>
    public static void FillOrScroll(ScrollViewer viewer, Grid page)
    {
        viewer.PreviewMouseWheel += PassWheelOn;
        page.Height = 600; // until the space is known
        page.LayoutUpdated += (_, _) =>
        {
            if (!page.IsVisible || viewer.ActualHeight <= 0) return;
            var needed = page.RowDefinitions.Sum(r => r.Height.IsStar ? r.MinHeight : r.ActualHeight);
            var height = Math.Max(viewer.ActualHeight, needed);
            if (Math.Abs(page.Height - height) > 0.5) page.Height = height;
        };
    }

    /// <summary>
    /// A table swallows the mouse wheel even when it cannot scroll further, so the page around it seems stuck.
    /// Then the wheel goes to the next scrolling area around it that can still move in that direction.
    /// </summary>
    private static void PassWheelOn(object page, MouseWheelEventArgs e)
    {
        var innermost = true;
        // The list of an open ComboBox is a window of its own: its parents end before the page, and nothing happens here.
        for (var at = e.OriginalSource as DependencyObject; at is not null; at = at is Visual ? VisualTreeHelper.GetParent(at) : LogicalTreeHelper.GetParent(at))
        {
            if (at is ComboBox box && (box.IsDropDownOpen || box.IsKeyboardFocusWithin)) return; // uses the wheel itself
            if (at is ScrollViewer viewer)
            {
                if (CanScroll(viewer, up: e.Delta > 0))
                {
                    if (innermost) return; // gets the wheel anyway
                    e.Handled = true;
                    viewer.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = UIElement.MouseWheelEvent });
                    return;
                }
                innermost = false;
            }
            if (ReferenceEquals(at, page)) return;
        }
    }

    private static bool CanScroll(ScrollViewer viewer, bool up) =>
        viewer.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled
        && (up ? viewer.VerticalOffset > 0.01 : viewer.VerticalOffset < viewer.ScrollableHeight - 0.01);
}
