using System.Windows;
using System.Windows.Controls;

namespace DiamondApiManager.Desktop.Views;

public partial class HistoryView
{
    /// <summary>Page width from which the columns of the list fit beside the details.</summary>
    private const double SideBySideFrom = 1000;

    public HistoryView()
    {
        InitializeComponent();
        PageLayout.FillOrScroll(Viewer, Page);
        SizeChanged += (_, e) => { if (e.WidthChanged) ApplyLayout(stacked: e.NewSize.Width < SideBySideFrom); };
    }

    private void ApplyLayout(bool stacked)
    {
        BodyRow.MinHeight = stacked ? 520 : 230;
        DetailsRow.Height = stacked ? new GridLength(1.7, GridUnitType.Star) : new GridLength(0);
        Splitter.Visibility = stacked ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumnSpan(EntryList, stacked ? 3 : 1);
        Grid.SetRow(DetailsCard, stacked ? 1 : 0);
        Grid.SetColumn(DetailsCard, stacked ? 0 : 2);
        Grid.SetColumnSpan(DetailsCard, stacked ? 3 : 1);
        DetailsCard.Margin = new Thickness(0, stacked ? 12 : 0, 0, 0);
    }
}
