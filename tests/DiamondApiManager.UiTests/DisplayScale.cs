using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DiamondApiManager.UiTests;

/// <summary>
/// Changes Settings > Display > Scale of the GitHub Windows machine for one test and puts the old value back.
/// Uses the same (undocumented) request as the Settings app, so programs get the real per-monitor DPI.
/// Refuses to run on a normal PC, whose screen is left alone.
/// </summary>
public sealed class DisplayScale : IDisposable
{
    private static readonly int[] Steps = [100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500];
    private readonly int _oldScale;

    public static bool Allowed => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";

    /// <summary>Without this Windows gives the test a scaled-down picture of the screen instead of real pixels. No difference at 100%.</summary>
    [ModuleInitializer]
    internal static void SeeRealPixels()
    {
        if (OperatingSystem.IsWindows()) SetProcessDpiAwarenessContext(-4); // per monitor, version 2
    }

    public DisplayScale(int percent)
    {
        if (!Allowed) throw new InvalidOperationException("The display scale is only changed on the GitHub Windows machine.");
        _oldScale = Offered().Current;
        Set(percent);
    }

    /// <summary>The scales Windows offers for the present screen size, and the one in use.</summary>
    public static (int Min, int Current, int Max) Offered()
    {
        var (min, current, max, _) = Read();
        return (Steps[0], Steps[current - min], Steps[Math.Min(max - min, Steps.Length - 1)]);
    }

    public static void Set(int percent)
    {
        var (min, _, max, source) = Read();
        var relative = Array.IndexOf(Steps, percent) + min; // Windows counts in steps from the recommended scale
        if (Array.IndexOf(Steps, percent) < 0 || relative > max)
            throw new InvalidOperationException($"Windows does not offer {percent}% here; the largest is {Offered().Max}%.");
        var packet = Packet(-4, 24, source);
        BitConverter.GetBytes(relative).CopyTo(packet, 20);
        Check(DisplayConfigSetDeviceInfo(packet), "set the scale");
        Thread.Sleep(2500);
        if (Offered().Current != percent) throw new InvalidOperationException($"The scale stayed at {Offered().Current}% instead of {percent}%.");
    }

    public void Dispose() => Set(_oldScale);

    private static (int Min, int Current, int Max, byte[] Source) Read()
    {
        const uint activePaths = 2;
        Check(GetDisplayConfigBufferSizes(activePaths, out var paths, out var modes), "count the screens");
        var pathData = new byte[paths * 72];
        var modeData = new byte[modes * 64];
        Check(QueryDisplayConfig(activePaths, ref paths, pathData, ref modes, modeData, IntPtr.Zero), "list the screens");
        if (paths == 0) throw new InvalidOperationException("No active screen.");
        var source = pathData[..12]; // adapter (8 bytes) and source id
        var packet = Packet(-3, 32, source);
        Check(DisplayConfigGetDeviceInfo(packet), "read the scale");
        return (BitConverter.ToInt32(packet, 20), BitConverter.ToInt32(packet, 24), BitConverter.ToInt32(packet, 28), source);
    }

    private static byte[] Packet(int type, int size, byte[] source)
    {
        var packet = new byte[size];
        BitConverter.GetBytes(type).CopyTo(packet, 0);
        BitConverter.GetBytes(size).CopyTo(packet, 4);
        source.CopyTo(packet, 8);
        return packet;
    }

    private static void Check(int code, string what)
    {
        if (code != 0) throw new InvalidOperationException($"Windows could not {what} (code {code}).");
    }

    public static int WindowDpi(IntPtr window) => (int)GetDpiForWindow(window);
    public static int SystemDpi => (int)GetDpiForSystem();

    /// <summary>The screen without the taskbar, in real pixels.</summary>
    public static System.Drawing.Rectangle WorkArea()
    {
        var r = new int[4];
        SystemParametersInfo(0x30, 0, r, 0);
        return System.Drawing.Rectangle.FromLTRB(r[0], r[1], r[2], r[3]);
    }

    /// <summary>The window as it is drawn, in real pixels: without the invisible border, which may lie over the edge of the screen.</summary>
    public static System.Drawing.Rectangle VisibleBounds(IntPtr window)
    {
        var r = new int[4];
        Check(DwmGetWindowAttribute(window, 9, r, 16), "tell where the window is");
        return System.Drawing.Rectangle.FromLTRB(r[0], r[1], r[2], r[3]);
    }

    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, [Out] int[] rect, int size);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")] private static extern bool SystemParametersInfo(uint action, uint param, [Out] int[] rect, uint flags);
    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint paths, [In, Out] byte[] pathData, ref uint modes, [In, Out] byte[] modeData, IntPtr topology);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo([In, Out] byte[] packet);
    [DllImport("user32.dll")] private static extern int DisplayConfigSetDeviceInfo([In] byte[] packet);
}
