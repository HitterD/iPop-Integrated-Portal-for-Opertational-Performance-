using IPop.Notifier.Core;

namespace IPop.Notifier.Windows;

/// Meeting ring wiring: who gets a card, the ringtone, and the answers. All on the UI thread.
public sealed partial class NotifierApp
{
    private RingFeed? ringFeed;
    private readonly RingGate<Notice> ringGate = new();
    private MeetingRingWindow? ringWindow;
    private Sounds.Tone? ringTone;
    private RingSounding? ringSounding;
    private readonly System.Windows.Forms.Timer soundBeat = new() { Interval = 250 };
    private readonly System.Windows.Forms.Timer ringTimer = new();
    /// The server pushes nothing for a cancelled meeting or a removed guest: while a card shows, its ring is looked up.
    private readonly System.Windows.Forms.Timer ringCheck = new() { Interval = 4000 };
    private long ringEndsAt;

    private void InitRings()
    {
        ringTimer.Tick += (_, _) => EndRing(missed: true);
        soundBeat.Tick += (_, _) => { if (ringTone is { } tone) ringSounding?.Beat(tone.Playing, tone.Failed, Environment.TickCount64); };
        ringCheck.Tick += (_, _) => { if (ringFeed is { } feed) _ = feed.RefreshAsync(); };
        popups.Absorb = n => ringGate.Absorb(n, n.EventType, n.TargetUrl, n.TargetKey, DateTime.UtcNow);
    }

    private void StartRings(long generationAtStart)
    {
        StopRings();
        var mine = new RingFeed(api);
        void Ui(Action a) => Post(() => { if (ReferenceEquals(ringFeed, mine) && generationAtStart == api.Generation) a(); });
        mine.Showing = () => ringGate.Current?.RingId;
        mine.Ringing += ring => Ui(() => _ = OfferRingAsync(ring));
        mine.Ended += e => Ui(() =>
        {
            if (ringGate.Ends(e)) EndRing(missed: false);
            if (e.RingId != Guid.Empty) ringGate.Over(e.RingId);
            // Answered in the web or on another device, card here or not.
            if (!e.ByMe) return;
            Log.Info("ring", "meeting " + e.Reason + " elsewhere; its invitation is taken down");
            ringGate.Answered(e.MeetingId, DateTime.UtcNow);
            popups.TakeInvites(e.MeetingId);
        });
        // Gone in the last seconds = it ran out on the server a moment before the card's own timer.
        mine.Gone += id => Ui(() => { if (ringGate.Current?.RingId == id) EndRing(missed: ringEndsAt - Environment.TickCount64 < 3000); });
        mine.CallStarted += () => Ui(() => EndRing(missed: true));
        ringFeed = mine;
        _ = mine.RefreshAsync();
    }

    private void StopRings()
    {
        var old = ringFeed;
        ringFeed = null;
        if (old is not null) _ = old.DisposeAsync().AsTask();
        // Signing out or switching accounts: nothing is reported, the web hears nothing and sounds by itself after 5 s.
        ringSounding = null;
        CloseRingCard();
        ringGate.Clear();
    }

    /// Do Not Disturb (Windows or full screen), iPop status Busy, paused pop-ups and a call I am in: no ring. The
    /// notification then follows the usual rules.
    private bool RingBlocked() => settings.Effective(DateTime.UtcNow).Popups != "on" || Native.UserIsBusy() || device.IPopBusy;

    private async Task OfferRingAsync(MeetingRing ring)
    {
        var started = Environment.TickCount64;
        if (ringGate.Current is not null || ring.Left() == TimeSpan.Zero || RingBlocked()) return;
        var feedNow = ringFeed;
        if (await InCallAsync() == true || await RingingCallAsync()) return;
        var left = ring.Left() - TimeSpan.FromMilliseconds(Environment.TickCount64 - started);
        if (!ReferenceEquals(ringFeed, feedNow) || left <= TimeSpan.Zero || !ringGate.Offer(ring)) return;

        ringGate.Hold(popups.TakeInvites(ring.MeetingId));
        Log.Info("ring", "meeting ring");
        var window = new MeetingRingWindow(ring, state.HideContent == true);
        window.Answered += action => Post(() => _ = AnswerRingAsync(window, action));
        window.FormClosed += (_, _) => { if (ReferenceEquals(ringWindow, window)) EndRing(missed: false, RingSounding.Dismissed); };
        ringWindow = window;
        window.Show();
        ringTone = Sounds.Loop("ringtone", settings.Effective(DateTime.UtcNow));
        ringSounding = new RingSounding(Reporter(ring.RingId));
        soundBeat.Start();
        ringTimer.Interval = Math.Max(1, (int)left.TotalMilliseconds);
        ringTimer.Start();
        ringEndsAt = Environment.TickCount64 + ringTimer.Interval;
        ringCheck.Start();
    }

    /// A 1:1 call ringing me right now goes first.
    private async Task<bool> RingingCallAsync()
    {
        try
        {
            using var res = await api.SendAsync(HttpMethod.Get, "api/calls/ringing");
            return IPop.Application.Notifier.NotifierUpdatePolicy.ReadCallStatus((int)res.StatusCode, await res.Content.ReadAsStringAsync()) == true;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException) { return false; }
    }

    private async Task AnswerRingAsync(MeetingRingWindow window, string action)
    {
        if (!ReferenceEquals(ringWindow, window) || ringGate.Current is not { } ring) return;
        EndRing(missed: false, action == "dismiss" ? RingSounding.Dismissed : RingSounding.Over);
        if (action == "join") OpenIPop(MeetingRing.JoinPath(ring.MeetingId));
        if (action is not ("join" or "decline")) return;
        try
        {
            using var res = await api.SendAsync(HttpMethod.Post, MeetingRing.AnswerPath(ring.MeetingId), new { action });
            // 404 / 409: the ring or the meeting is over already, nothing left to decline.
            // A lost "join" only leaves my other devices ringing; entering the room stops them anyway.
            if (res.IsSuccessStatusCode || (int)res.StatusCode is 404 or 409 || action == "join") return;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException) { if (action == "join") return; }
        Post(() => tray.ShowBalloonTip(4000, "iPop", "Your decline wasn't sent. Open the meeting in iPop to answer.", ToolTipIcon.Warning));
    }

    /// "I am sounding this ring" (RingSounding), as this PC's device.
    private Func<bool, string?, Task<int>> Reporter(Guid ringId) => async (sounding, reason) =>
    {
        if (api.Session?.DeviceKey is not { } deviceKey) return 0;
        using var res = await api.SendAsync(HttpMethod.Post, $"api/meeting-rooms/rings/{ringId}/sounding",
            sounding ? new { deviceKey, sounding } : (object)new { deviceKey, sounding, reason });
        return (int)res.StatusCode;
    };

    private void EndRing(bool missed, string reason = RingSounding.Over)
    {
        var back = ringGate.End(missed, DateTime.UtcNow);
        CloseRingCard(reason);
        foreach (var n in back) popups.Restore(n);
    }

    private void CloseRingCard(string reason = RingSounding.Over)
    {
        ringTimer.Stop();
        ringCheck.Stop();
        soundBeat.Stop();
        _ = ringSounding?.Stop(reason);
        ringSounding = null;
        ringTone?.Dispose();
        ringTone = null;
        var window = ringWindow;
        ringWindow = null;
        if (window is { IsDisposed: false }) window.Close();
    }
}
