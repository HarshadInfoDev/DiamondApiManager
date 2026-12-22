using System.Windows;
using System.Windows.Controls;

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
        CompaniesGrid.Tag = layout;
    }
}
