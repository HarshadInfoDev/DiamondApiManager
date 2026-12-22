using System.Runtime.InteropServices;

namespace DiamondApiManager.UiTests;

/// <summary>
/// Gives the GitHub Windows machine (1024x768 by default) a larger screen for one test and puts the old size back.
/// Windows does not let a window grow beyond the screen. Does nothing on a normal PC, whose screen is left alone.
/// </summary>
public sealed class DisplaySize : IDisposable
{
    private const uint WidthAndHeight = 0x00080000 | 0x00100000; // DM_PELSWIDTH | DM_PELSHEIGHT
    private readonly bool _changed;

    public DisplaySize(uint width, uint height)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") return;
        var mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>(), Fields = WidthAndHeight, Width = width, Height = height };
        var result = ChangeDisplaySettings(ref mode, 0);
        if (result != 0) throw new InvalidOperationException($"The screen could not be set to {width}x{height} (code {result}).");
        _changed = true;
        Thread.Sleep(1500);
    }

    public static (int Width, int Height) Current => (GetSystemMetrics(0), GetSystemMetrics(1));

    public void Dispose()
    {
        if (_changed) ResetDisplaySettings(IntPtr.Zero, 0);
    }

    // DEVMODEW, 220 bytes; only the fields used here are named.
    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DevMode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(72)] public uint Fields;
        [FieldOffset(172)] public uint Width;
        [FieldOffset(176)] public uint Height;
    }

    [DllImport("user32.dll", EntryPoint = "ChangeDisplaySettingsW")]
    private static extern int ChangeDisplaySettings(ref DevMode mode, uint flags);

    [DllImport("user32.dll", EntryPoint = "ChangeDisplaySettingsW")]
    private static extern int ResetDisplaySettings(IntPtr mode, uint flags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
