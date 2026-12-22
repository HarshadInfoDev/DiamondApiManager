using System.Windows;
using System.Windows.Controls;

namespace DiamondApiManager.Desktop.Views;

public partial class ReportsView
{
    /// <summary>Page width from which a complete report, with its messages, fits beside the list.</summary>
    private const double SideBySideFrom = 1060;

    public ReportsView()
    {
        InitializeComponent();
        PageLayout.FillOrScroll(Viewer, Page);
        SizeChanged += (_, e) => { if (e.WidthChanged) ApplyLayout(stacked: e.NewSize.Width < SideBySideFrom); };
    }

    private void ApplyLayout(bool stacked)
    {
        ListColumn.Width = stacked ? new GridLength(1, GridUnitType.Star) : new GridLength(520);
        ReportColumn.Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        ListRow.MinHeight = stacked ? 190 : 0;
        ReportRow.MinHeight = stacked ? 300 : 0;
        ReportRow.Height = stacked ? new GridLength(1.5, GridUnitType.Star) : new GridLength(0);
        ListPanel.Margin = stacked ? new Thickness(0, 0, 0, 12) : new Thickness(0, 0, 16, 0);
        Grid.SetColumn(ReportCard, stacked ? 0 : 1);
        Grid.SetRow(ReportCard, stacked ? 1 : 0);
    }
}
