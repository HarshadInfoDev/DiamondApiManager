using System.Windows;
using System.Windows.Controls;

namespace DiamondApiManager.Desktop.Views;

public partial class ApiConfigView
{
    /// <summary>Page width from which the settings still have enough room beside the tests.</summary>
    private const double SideBySideFrom = 900;

    public ApiConfigView()
    {
        InitializeComponent();
        PageLayout.FillOrScroll(Viewer, Page);
        SizeChanged += (_, e) => { if (e.WidthChanged) ApplyLayout(stacked: e.NewSize.Width < SideBySideFrom); };
    }

    private void ApplyLayout(bool stacked)
    {
        SettingsRow.MinHeight = stacked ? 340 : 200;
        SettingsTabs.Margin = stacked ? new Thickness(0, 0, 0, 12) : new Thickness(0, 0, 16, 0);
        Grid.SetColumnSpan(SettingsTabs, stacked ? 2 : 1);
        Grid.SetRow(TestsPanel, stacked ? 2 : 1);
        Grid.SetColumn(TestsPanel, stacked ? 0 : 1);
        Grid.SetColumnSpan(TestsPanel, stacked ? 2 : 1);
    }
}
