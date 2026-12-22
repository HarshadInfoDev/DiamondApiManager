using System.Windows.Controls;
using DiamondApiManager.Desktop.ViewModels;
using DiamondApiManager.Domain.Diamonds;

namespace DiamondApiManager.Desktop.Views;

public partial class DownloadView
{
    public DownloadView()
    {
        InitializeComponent();
        PageLayout.FillOrScroll(Viewer, Page);
        // Beside the buttons the page text needs about 180; without that room it goes below them instead of wrapping letter by letter.
        Pager.SizeChanged += (_, e) => DockPanel.SetDock(PagerButtons, e.NewSize.Width < 540 ? Dock.Top : Dock.Right);
    }

    private DownloadViewModel? Vm => DataContext as DownloadViewModel;

    /// <summary>Sort the complete result set (not only the visible page).</summary>
    private void Grid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (Vm is null || string.IsNullOrEmpty(e.Column.SortMemberPath)) return;
        var direction = Vm.SortBy(e.Column.SortMemberPath);
        foreach (var c in ResultsGrid.Columns) if (c != e.Column) c.SortDirection = null;
        e.Column.SortDirection = direction;
    }

    /// <summary>Individual markup / manual final price edits go through the pricing rules, never directly to the price.</summary>
    private void Grid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit || Vm is null) return;
        if (e.EditingElement is TextBox { Tag: string column } box && e.Row.Item is Diamond d)
            Vm.OnRowPricingEdited(d, column, box.Text);
    }

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Vm is not null) Vm.SelectedItems = ResultsGrid.SelectedItems.Cast<object>().ToList();
    }
}
