using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DiamondApiManager.Desktop.Views;

public partial class CompaniesView
{
    // Page widths from which the company name (225) still fits beside the other columns, a scroll bar and the editor.
    private const double WideFrom = 1254;
    private const double MediumFrom = 1104;

    public CompaniesView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => { if (e.WidthChanged) ApplyLayout(e.NewSize.Width); };
        Loaded += (_, _) => ShowCurrentSort();
        SortBox.SelectionChanged += (_, _) => Sort();
        CompaniesGrid.Sorting += (_, _) => SortBox.SelectedIndex = -1; // sorted by a column header instead
    }

    /// <summary>The order survives leaving the page, so the box has to match it when the page is opened again.</summary>
    private void ShowCurrentSort()
    {
        var current = string.Join(",", CompaniesGrid.Items.SortDescriptions
            .Select(d => (d.Direction == ListSortDirection.Descending ? "-" : "") + d.PropertyName));
        SortBox.SelectedItem = SortBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == current);
    }

    private void Sort()
    {
        if (SortBox.SelectedItem is not ComboBoxItem { Tag: string by }) return;
        foreach (var column in CompaniesGrid.Columns) column.SortDirection = null;
        CompaniesGrid.Items.SortDescriptions.Clear(); // the order of the list itself: favourites, then names
        if (by.Length > 0)
            CompaniesGrid.Items.SortDescriptions.Add(new SortDescription(by.TrimStart('-'),
                by[0] == '-' ? ListSortDirection.Descending : ListSortDirection.Ascending));
    }

    /// <summary>
    /// Wide: every column. Medium: the created date moves below the name. Compact: everything moves below the name.
    /// Depends on the width only, so nothing moves under the mouse while a row is being clicked.
    /// </summary>
    private void ApplyLayout(double width)
    {
        var layout = width >= WideFrom ? "Wide" : width >= MediumFrom ? "Medium" : "Compact";
        EditorColumn.Width = new GridLength(layout == "Wide" ? 400 : 360);
        CreatedColumn.Visibility = layout == "Wide" ? Visibility.Visible : Visibility.Collapsed;
        ApisColumn.Visibility = StatusColumn.Visibility = ActionsColumn.Visibility =
            layout == "Compact" ? Visibility.Collapsed : Visibility.Visible;
        SortBar.Visibility = layout == "Wide" ? Visibility.Collapsed : Visibility.Visible;
        CompaniesGrid.Tag = layout;

        // The grid keeps an old width for the name after columns were hidden; setting it again makes it fill the space.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            NameColumn.Width = new DataGridLength(NameColumn.MinWidth);
            NameColumn.Width = new DataGridLength(1, DataGridLengthUnitType.Star);
        });
    }
}
