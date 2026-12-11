using System.Windows;

namespace DiamondApiManager.Desktop;

public partial class MainWindow
{
    public MainWindow()
    {
        InitializeComponent();
        // Fit smaller screens (e.g. 1366x768 laptops) instead of opening partly off-screen.
        var work = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, work.Width);
        MinHeight = Math.Min(MinHeight, work.Height);
        Width = Math.Min(Width, work.Width * 0.96);
        Height = Math.Min(Height, work.Height * 0.96);
        if (work.Width < 1280 || work.Height < 760) WindowState = WindowState.Maximized;
    }
}
