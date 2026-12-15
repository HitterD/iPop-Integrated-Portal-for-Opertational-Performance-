using System.Runtime.InteropServices;

namespace CaptureSpike.Win32;

internal readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public override string ToString() => $"{Width}x{Height}@({Left},{Top})";
}

internal sealed record MonitorInfo(
    int Index,
    nint HMonitor,
    string DeviceName,
    bool Primary,
    PixelRect Bounds);

/// Enumerates physical monitors in virtual-desktop pixel coordinates (Per-Monitor DPI v2).
internal static unsafe class Monitors
{
    private const uint MonitorinfoFPrimary = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoExW
    {
        public int cbSize;
        public PixelRect rcMonitor;
        public PixelRect rcWork;
        public uint dwFlags;
        public fixed char szDevice[32];
    }

    private delegate int MonitorEnumProc(nint hMonitor, nint hdc, PixelRect* lprcMonitor, nint dwData);

    [DllImport("user32.dll")]
    private static extern int SetProcessDpiAwarenessContext(nint value);

    [DllImport("user32.dll")]
    private static extern int EnumDisplayMonitors(nint hdc, nint lprcClip, MonitorEnumProc lpfnEnum, nint dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMonitorInfoW(nint hMonitor, MonitorInfoExW* lpmi);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    /// Must be called once at startup before enumerating monitors or capturing frames.
    public static void EnablePerMonitorDpiV2()
    {
        // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = (DPI_AWARENESS_CONTEXT)-4
        _ = SetProcessDpiAwarenessContext(-4);
    }

    public static IReadOnlyList<MonitorInfo> List()
    {
        var raw = new List<(nint HMon, string Name, bool Primary, PixelRect Bounds)>();
        EnumDisplayMonitors(0, 0, (hMon, _, _, _) =>
        {
            MonitorInfoExW info = default;
            info.cbSize = sizeof(MonitorInfoExW);
            if (GetMonitorInfoW(hMon, &info) != 0)
            {
                var name = new string(info.szDevice).TrimEnd('\0');
                raw.Add((hMon, name, (info.dwFlags & MonitorinfoFPrimary) != 0, info.rcMonitor));
            }
            return 1;
        }, 0);

        return raw
            .OrderByDescending(m => m.Primary)
            .ThenBy(m => m.Bounds.Left)
            .ThenBy(m => m.Bounds.Top)
            .Select((m, i) => new MonitorInfo(i, m.HMon, m.Name, m.Primary, m.Bounds))
            .ToList();
    }

    public static PixelRect VirtualBounds()
    {
        int x = GetSystemMetrics(76); // SM_XVIRTUALSCREEN
        int y = GetSystemMetrics(77); // SM_YVIRTUALSCREEN
        int w = GetSystemMetrics(78); // SM_CXVIRTUALSCREEN
        int h = GetSystemMetrics(79); // SM_CYVIRTUALSCREEN
        return new PixelRect(x, y, x + w, y + h);
    }
}
