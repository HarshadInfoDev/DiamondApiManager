using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace DiamondApiManager.Desktop;

public partial class MainWindow
{
    private readonly double _minWidth;
    private readonly double _minHeight;

    public MainWindow()
    {
        InitializeComponent();
        (_minWidth, _minHeight) = (MinWidth, MinHeight);
        // Fit smaller screens (e.g. 1366x768 laptops) instead of opening partly off-screen.
        var work = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, work.Width);
        MinHeight = Math.Min(MinHeight, work.Height);
        Width = Math.Min(Width, work.Width * 0.96);
        Height = Math.Min(Height, work.Height * 0.96);
        if (work.Width < 1280 || work.Height < 760) WindowState = WindowState.Maximized;

        // Changing the display scale or the taskbar, or moving to another monitor, changes the room while the window is open.
        DpiChanged += (_, _) => FitScreen();
        SystemParameters.StaticPropertyChanged += (_, e) => { if (e.PropertyName == nameof(SystemParameters.WorkArea)) FitScreen(); };
    }

    /// <summary>Keeps the window, and its smallest size, within the monitor it is on. SystemParameters only knows the scale at program start.</summary>
    private void FitScreen()
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(new WindowInteropHelper(this).Handle, 2 /* nearest */), ref info)) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var width = (info.WorkRight - info.WorkLeft) / dpi.DpiScaleX;
        var height = (info.WorkBottom - info.WorkTop) / dpi.DpiScaleY;
        MinWidth = Math.Min(_minWidth, width);
        MinHeight = Math.Min(_minHeight, height);
        if (WindowState != WindowState.Normal) return;
        if (ActualWidth > width) Width = width;
        if (ActualHeight > height) Height = height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size, Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom, Flags;
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, int flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
