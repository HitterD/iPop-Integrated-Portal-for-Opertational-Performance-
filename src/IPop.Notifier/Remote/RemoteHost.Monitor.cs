using System.Text.Json.Nodes;
using IPop.Notifier.Core;
using IPop.Notifier.Windows;

namespace IPop.Notifier.Remote;

/// Which monitor is shared (hotfix 1.8.3). WebView2 shares one whole screen and picks it by name without a picker:
/// "Entire screen" with one monitor, "Screen 1", "Screen 2"… with several. The name is fixed per WebView2 environment,
/// so switching monitor = a new hidden host page in that monitor's environment, which joins the same LiveKit room with
/// a fresh token; the old page leaves once the new picture is up (the helper sees a short swap, never a dropped
/// session). Input and the green frame follow the shared monitor.
public sealed partial class RemoteHost
{
    private string preset = "auto";
    private HostPage? leaving;

    /// What the host page shares (it no longer crops anything): one whole screen.
    private static object Screen() => new { multi = false };

    private static string Preset(string? p) => p is "smooth" or "quality" ? p : "auto";

    /// The Screen.AllScreens order Chromium uses for "Screen N" is EnumDisplayMonitors order; Monitors.List() puts
    /// the main monitor first. Both are mapped through the monitor's bounds.
    private static string SourceFor(int index)
    {
        var all = System.Windows.Forms.Screen.AllScreens;
        if (all.Length < 2) return WebHost.CaptureSourceFor(0, 1);
        var target = Monitors.List()[Math.Clamp(index, 0, all.Length - 1)];
        var n = Array.FindIndex(all, s => s.Bounds == target.Bounds);
        return WebHost.CaptureSourceFor(n < 0 ? 0 : n, all.Length);
    }

    private HostPage NewPage(Guid id, Action<HostPage> onReady, int? forMonitor = null)
    {
        var p = new HostPage(this, SourceFor(forMonitor ?? monitor));
        p.Ready += () => { if (!p.IsDisposed) onReady(p); };
        p.WebViewFailed += failure => Post(() =>
        {
            if (sessionId != id || !ReferenceEquals(p, page)) return;
            // A monitor switch that can't even make its page falls back to the monitor being shared.
            if (sw.Active && ReferenceEquals(p, sw.NewPage)) { SwitchFailed("WebView2: " + failure.Message, connected: false); return; }
            balloon("Remote help", "Your screen couldn't be shared. ICT has been told.", ToolTipIcon.Warning);
            _ = EndAsync("error");
        });
        p.CreateControl();
        _ = p.Handle;
        return p;
    }

    internal static readonly TimeSpan SwitchDeadline = TimeSpan.FromSeconds(15);

    /// The helper picked Monitor 1 / Monitor 2 (no "All" yet): a host page for that screen captures it, joins the room
    /// (replacing the current page, same identity) and the previous page leaves. If it fails, the old monitor stays.
    private void SwitchMonitor(int index, bool force = false)
    {
        var count = System.Windows.Forms.Screen.AllScreens.Length;
        if (sessionId is not { } id || lastJoin is null || page is null) return;
        if (sw.Begin(index == Monitors.All ? 0 : index, count, force) is not { } next) { SendMonitors(); return; }
        var run = sw.Run;
        input.ReleaseAll();
        Log.Info("remote", $"monitor switch {monitor} → {next} ({SourceFor(next)}) {Monitors.Bounds(next)}");
        // The viewer holds its picture and doesn't show "reconnecting" while the host page is swapped.
        page.Send(new { type = "send", topic = "ctl", msg = new { t = "swap", index = next, on = true } });
        _ = SwitchPageAsync(id, next, run);
    }

    private async Task SwitchPageAsync(Guid id, int next, int run)
    {
        // A fresh token for the new page; the current page keeps sharing until the new one replaces it.
        JsonNode? join = null;
        try { join = await api.GetJsonAsync($"api/notifier/remote/sessions/{id}/join"); }
        catch (Exception ex) { Log.Warn("remote", "monitor switch: join failed " + ex.GetType().Name); }
        Post(() =>
        {
            if (sessionId != id || !sw.IsRun(run)) return;
            if (join is null) { SwitchFailed("no session token", connected: false); return; }
            lastJoin = join;
            try { leaving?.Dispose(); } catch { }
            leaving = page;
            page = NewPage(id, p => p.Send(new { type = "join", info = join, quality = preset, screen = Screen() }), next);
            sw.PageCreated(page);
            // The page says "connected" when it has entered the room: only then does a fallback need a rejoin.
            _ = Task.Delay(SwitchDeadline).ContinueWith(_ => Post(() =>
            {
                if (sessionId == id && sw.IsRun(run)) SwitchFailed($"not sharing within {SwitchDeadline.TotalSeconds:0} s", connected: sw.NewPageConnected);
            }));
        });
    }

    /// A host page shares its screen. Only the switch's NEW page commits the switch; the old page rejoining in the
    /// middle of a switch still shares the old monitor (1.8.4).
    private void Shared(HostPage from, JsonNode? joined)
    {
        var outcome = sw.Shared(from);
        input.Monitor = Monitors.Bounds(monitor);
        if (frame is not null) frame.Bounds = input.Monitor;
        if (outcome == MonitorSwitch.Outcome.NotTheNewPage)
        {
            Log.Info("remote", $"sharing monitor {monitor} again (switch to {sw.Target} still running)");
            return;
        }
        Retire(leaving);
        if (outcome == MonitorSwitch.Outcome.Committed) page?.Send(new { type = "send", topic = "ctl", msg = new { t = "swap", on = false } });
        // A failure that happened while this page was rejoining: tell the helper now (the first message was lost).
        if (sw.TakeUntoldFailure() is { } untold) page?.Send(new { type = "send", topic = "ctl", msg = new { t = "swap", on = false, failed = untold } });
        Log.Info("remote", $"sharing monitor {monitor} {input.Monitor} picture {joined?["w"]}x{joined?["h"]}@{joined?["fps"]}");
    }

    /// The new page couldn't share: back to the page that was sharing (it is still in the room unless the new page
    /// already connected and replaced it, then it rejoins). The session goes on; the helper is told.
    private void SwitchFailed(string why, bool connected)
    {
        var to = sw.Fail(oldPageRejoins: connected);
        Log.Warn("remote", $"monitor switch to {to} failed ({why}); staying on {monitor}");
        var failed = page;
        if (leaving is { IsDisposed: false } back) { page = back; leaving = null; }
        if (failed is not null && !ReferenceEquals(failed, page))
        {
            try { failed.Send(new { type = "leave" }); } catch { }
            _ = Task.Delay(1500).ContinueWith(_ => Post(() => { try { failed.Dispose(); } catch { } }));
        }
        input.Monitor = Monitors.Bounds(monitor);
        page?.Send(new { type = "send", topic = "ctl", msg = new { t = "swap", on = false, failed = to } });
        SendMonitors();
        if (connected) _ = RejoinAsync("monitor switch failed");
    }

    private void Retire(HostPage? old)
    {
        if (old is null || ReferenceEquals(old, page)) return;
        if (ReferenceEquals(old, leaving)) leaving = null;
        try { old.Send(new { type = "leave" }); } catch { }
        _ = Task.Delay(1500).ContinueWith(_ => Post(() => { try { old.Dispose(); } catch { } }));
    }

    private void SendMonitors() => page?.Send(new { type = "send", topic = "ctl", msg = Monitors.Describe(monitor, System.Windows.Forms.Screen.AllScreens.Length > 1) });
}
