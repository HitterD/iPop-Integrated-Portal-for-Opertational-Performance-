using IPop.Application.Notifier;
using Xunit;

namespace IPop.Tests;

/// 1.8.2: the update and remote-help windows scale to the screen's DPI and never exceed its working area, like the
/// Inbox/Settings/Devices windows (NotifierFixedWindowSizeTests).
public class NotifierWindowFitTests
{
    private static string Src(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPop.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, "src", "IPop.Notifier", relative));
    }

    [Theory]
    [InlineData(520, 440, 96, 1920, 1040, 520, 440)]    // plenty of room: the standard size, unscaled
    [InlineData(520, 440, 144, 1920, 1040, 780, 660)]   // 150 % scaling
    [InlineData(900, 600, 144, 1366, 728, 1330, 692)]   // small laptop at 150 %: capped to the area minus a margin
    [InlineData(900, 600, 96, 800, 560, 776, 536)]      // tiny screen
    public void Standard_scales_to_dpi_and_never_exceeds_the_work_area(int lw, int lh, int dpi, int aw, int ah, int w, int h) =>
        Assert.Equal((w, h), WindowFit.Standard(lw, lh, dpi, aw, ah));

    [Fact]
    public void Corner_and_center_stay_inside_the_work_area_of_a_second_monitor()
    {
        // A monitor to the left of the primary one (negative X) and one with a taskbar at the top.
        var (x, y) = WindowFit.BottomRight(520, 440, areaLeft: -1920, areaTop: 40, areaWidth: 1920, areaHeight: 1040, dpi: 96);
        Assert.Equal((-1920 + 1920 - 520 - 16, 40 + 1040 - 440 - 16), (x, y));
        // Bigger than the area (cannot happen after Standard, but never place off-screen to the top-left).
        var (cx, cy) = WindowFit.Center(2000, 2000, 0, 0, 1366, 728);
        Assert.Equal((0, 0), (cx, cy));
        Assert.Equal((423, 144), WindowFit.Center(520, 440, 0, 0, 1366, 728));
    }

    [Fact]
    public void Update_and_remote_help_windows_use_the_shared_fit_not_a_raw_size()
    {
        var panels = Src(Path.Combine("Windows", "PanelWindows.cs"));
        var remote = Src(Path.Combine("Remote", "RemoteWindows.cs"));
        Assert.Contains("FitStandardSize(UpdateSize)", panels);
        Assert.DoesNotContain("base(\"update.html\", new Size(", panels);
        Assert.DoesNotContain("Screen.PrimaryScreen", panels.Substring(panels.IndexOf("class UpdateWindow", StringComparison.Ordinal), 900));
        Assert.Contains("FitStandardSize(asking ? AskSize : HelpSize)", remote);
        Assert.DoesNotContain("new Size(440, 380) : new Size(900, 600)", remote);
        Assert.DoesNotContain("Screen.PrimaryScreen", remote.Substring(0, remote.IndexOf("class ViewerWindow", StringComparison.Ordinal)));
        Assert.DoesNotContain("* scale)", remote.Substring(0, remote.IndexOf("class ViewerWindow", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(96, 1920, 1040, 480, 680)]    // 100 %: the standard size
    [InlineData(120, 1366, 728, 600, 698)]    // 1366x768 at 125 %: capped to the work area minus the margin
    [InlineData(144, 1366, 728, 720, 692)]    // 1366x768 at 150 %: ~461 logical px tall, the page's smallest tier
    public void Sign_in_window_fits_480x680_to_the_work_area(int dpi, int aw, int ah, int w, int h) =>
        Assert.Equal((w, h), WindowFit.Standard(480, 680, dpi, aw, ah));

    [Fact]
    public void Sign_in_window_uses_the_shared_fit_and_can_cancel_the_browser_wait()
    {
        var panels = Src(Path.Combine("Windows", "PanelWindows.cs"));
        Assert.Contains("SignInSize = new(480, 680)", panels);
        Assert.Contains("FitStandardSize(SignInSize)", panels);
        Assert.DoesNotContain("new Size(480, 760)", panels);
        Assert.Contains("\"cancelBrowser\"", panels);
        Assert.Contains("BrowserCancelled +=", Src(Path.Combine("Windows", "NotifierApp.cs")));
        Assert.Contains("base(\"update.html\", UpdateSize, noActivate: true)", panels);
    }
}
