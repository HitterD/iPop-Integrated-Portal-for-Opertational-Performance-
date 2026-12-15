namespace IPop.Application.Notifier;

/// How big a Notifier window opens on a given screen (shared by every fixed-size window; tested in IPop.Tests).
/// Sizes are logical (96 dpi); the window gets them scaled to its screen's DPI, never larger than the working area
/// minus a small margin, so a 150 % laptop or a 1366×768 screen never cuts a window off.
public static class WindowFit
{
    public const int LogicalGap = 12;

    /// Client size in device pixels.
    public static (int Width, int Height) Standard(int logicalWidth, int logicalHeight, int dpi, int areaWidth, int areaHeight)
    {
        var gap = Scale(LogicalGap, dpi);
        return (Math.Max(1, Math.Min(Scale(logicalWidth, dpi), areaWidth - 2 * gap)),
                Math.Max(1, Math.Min(Scale(logicalHeight, dpi), areaHeight - 2 * gap)));
    }

    /// Top-left of a window of this size sitting in the bottom-right corner of the working area (an inset of
    /// <paramref name="logicalInset"/> from the edges), kept inside the area.
    public static (int X, int Y) BottomRight(int width, int height, int areaLeft, int areaTop, int areaWidth, int areaHeight, int dpi, int logicalInset = 16)
    {
        var inset = Scale(logicalInset, dpi);
        return (Math.Max(areaLeft, areaLeft + areaWidth - width - inset), Math.Max(areaTop, areaTop + areaHeight - height - inset));
    }

    /// Top-left of a window of this size centred in the working area (never above/left of it).
    public static (int X, int Y) Center(int width, int height, int areaLeft, int areaTop, int areaWidth, int areaHeight) =>
        (Math.Max(areaLeft, areaLeft + (areaWidth - width) / 2), Math.Max(areaTop, areaTop + (areaHeight - height) / 2));

    private static int Scale(int logical, int dpi) => (int)Math.Round(logical * dpi / 96.0);
}
