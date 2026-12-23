using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DiamondApiManager.Desktop;

public partial class MainWindow
{
    private readonly double _minWidth;
    private readonly double _minHeight;
    /// <summary>The monitor the window was last fitted to.</summary>
    private IntPtr _monitor;
    private Box _work;
    /// <summary>The room changed while the window was maximised, minimised or being dragged.</summary>
    private bool _fitLater;
    private bool _dragging;
    private bool _moved;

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
        if (work.Width < 1280 || work.Height < 760)
        {
            WindowState = WindowState.Maximized;
            _fitLater = true;
        }

        // Changing the display scale or the taskbar, or moving to another monitor, changes the room while the window is open.
        DpiChanged += (_, _) => FitScreenSoon(mayMove: true);
        SystemParameters.StaticPropertyChanged += (_, e) => { if (e.PropertyName == nameof(SystemParameters.WorkArea) && RoomChanged()) FitScreenSoon(mayMove: true); };
        StateChanged += (_, _) => FitScreenIfNeeded();
        LocationChanged += (_, _) => FitScreenIfNeeded(); // e.g. Windows+Shift+Arrow, which is not a drag
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var window = new WindowInteropHelper(this).Handle;
        _monitor = MonitorFromWindow(window, Nearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (GetMonitorInfo(_monitor, ref info)) _work = info.Work;
        HwndSource.FromHwnd(window)?.AddHook(WatchDragging);
    }

    /// <summary>False when only the taskbar of another monitor changed: then a window stays where the user put it.</summary>
    private bool RoomChanged()
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var monitor = MonitorFromWindow(new WindowInteropHelper(this).Handle, Nearest);
        return monitor != _monitor || !GetMonitorInfo(monitor, ref info) || !info.Work.Equals(_work);
    }

    /// <summary>While the user drags the window it is left alone. Afterwards it is fitted only if it was dropped on another monitor.</summary>
    private IntPtr WatchDragging(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int enterSizeMove = 0x0231, moving = 0x0216, exitSizeMove = 0x0232;
        switch (message)
        {
            case enterSizeMove:
                (_dragging, _moved) = (true, false);
                break;
            case moving: // not sent when the user changes the size
                _moved = true;
                break;
            case exitSizeMove:
                _dragging = false;
                var monitor = MonitorFromWindow(window, Nearest);
                if (_fitLater || (_moved && monitor != _monitor)) FitScreenSoon(mayMove: false);
                (_monitor, _fitLater) = (monitor, false);
                break;
        }
        return IntPtr.Zero;
    }

    private void FitScreenIfNeeded()
    {
        if (_dragging || _monitor == IntPtr.Zero || WindowState != WindowState.Normal) return;
        if (_fitLater) FitScreenSoon(mayMove: true);
        else if (MonitorFromWindow(new WindowInteropHelper(this).Handle, Nearest) != _monitor) FitScreenSoon(mayMove: false);
    }

    /// <summary>After Windows and WPF have finished the change that is being reported.</summary>
    private void FitScreenSoon(bool mayMove) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => FitScreen(mayMove));

    /// <summary>
    /// Keeps the window, and its smallest size, within the monitor it is on. SystemParameters only knows the scale at program start.
    /// A window that has room there is moved only when <paramref name="mayMove"/> is set: the user may have put it over the edge.
    /// </summary>
    private void FitScreen(bool mayMove)
    {
        var window = new WindowInteropHelper(this).Handle;
        if (window == IntPtr.Zero) return; // closed
        if (_dragging)
        {
            _fitLater = true;
            return;
        }
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var monitor = MonitorFromWindow(window, Nearest);
        if (!GetMonitorInfo(monitor, ref info)) return;
        (_monitor, _work) = (monitor, info.Work);
        var work = info.Work;
        var dpi = VisualTreeHelper.GetDpi(this);
        MinWidth = Math.Min(_minWidth, work.Width / dpi.DpiScaleX);
        MinHeight = Math.Min(_minHeight, work.Height / dpi.DpiScaleY);
        _fitLater = WindowState != WindowState.Normal;
        if (_fitLater || !GetWindowRect(window, out var box)) return;

        // Windows draws a window a few pixels smaller than it is: an invisible border to grab, which may lie over the edge of the screen.
        if (DwmGetWindowAttribute(window, 9 /* visible frame */, out var visible, Marshal.SizeOf<Box>()) != 0
            || !IsBorder(visible.Left - box.Left) || !IsBorder(visible.Top - box.Top) || !IsBorder(box.Right - visible.Right) || !IsBorder(box.Bottom - visible.Bottom))
            visible = box; // unknown, or still that of the maximised window
        var width = visible.Width > work.Width + 1 ? work.Width : box.Width;
        var height = visible.Height > work.Height + 1 ? work.Height : box.Height;
        var tooLarge = width != box.Width || height != box.Height;
        if (!tooLarge && !mayMove) return;
        var left = Math.Max(work.Left - (visible.Left - box.Left), Math.Min(box.Left, work.Right + (box.Right - visible.Right) - width));
        var top = Math.Max(work.Top - (visible.Top - box.Top), Math.Min(box.Top, work.Bottom + (box.Bottom - visible.Bottom) - height));
        if (tooLarge || left != box.Left || top != box.Top)
            SetWindowPos(window, IntPtr.Zero, left, top, width, height, 0x0004 | 0x0010 /* keep the order of windows, do not activate */);
    }

    private static bool IsBorder(int pixels) => pixels is >= 0 and <= 40;

    private const int Nearest = 2;

    /// <summary>In real pixels, like everything Windows itself reports.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Box
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Box Monitor, Work;
        public int Flags;
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, int flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Box box);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int left, int top, int width, int height, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Box value, int size);
}
