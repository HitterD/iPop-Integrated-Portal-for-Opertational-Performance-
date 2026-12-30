using IPop.Application.MeetingRooms;
using IPop.Application.Realtime;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// "Come in now": someone invited me to a meeting that is running. The server decides whether to ring (not while Busy, in quiet
/// hours, on a call or in a room); this tab checks again, counts the 30 seconds down and rings. The invitation itself is a
/// normal notification, so a missed ring is never lost.
public partial class CallState
{
    /// The ring on screen (MeetingRingCard), or null.
    public MeetingRingDto? MeetingRing { get; private set; }

    /// Set by MeetingRoomState: in a room already, so nobody is rung out of it.
    public Func<bool>? InMeetingRoom { get; set; }

    /// The ring went away: "joined" | "declined" (here or on another device), "missed" (time ran out, or a call or another
    /// meeting came first).
    public event Action<MeetingRingDto, string>? MeetingRingClosed;

    /// Answered, joined, cancelled or taken off, also after the ring itself was over (meeting id).
    public event Action<Guid>? MeetingRingSettled;

    /// Someone I rang said no.
    public event Action<MeetingRingAnsweredDto>? MeetingRingAnswered;

    private CancellationTokenSource? _ringTimer;
    private MeetingRingSound? _ringSound;
    private sealed record ThisPcDto(List<Guid>? ThisPcRingDevices = null);

    /// Tests set the clock.
    internal TimeProvider RingClock { get; set; } = TimeProvider.System;
    private MeetingRingSound RingSound => _ringSound ??= new(
        async () => (await _auth.GetResultAsync<ThisPcDto>("/api/notifier/me")).Value?.ThisPcRingDevices ?? [],
        async () => { if (!_auth.IsBusy) try { await _js.InvokeVoidAsync("ipopAudio.playRingtone"); } catch (JSException) { } },
        async () => { try { await _js.InvokeVoidAsync("ipopAudio.stopAudioTones"); } catch (JSException) { } }, RingClock);
    private bool _ringWatched;

    private void WatchMeetingRings(HubConnection hub)
    {
        hub.On<MeetingRingDto>(MeetingRingEvents.Ring, ShowMeetingRingAsync);
        hub.On<MeetingRingEndedDto>(MeetingRingEvents.Ended, OnMeetingRingEndedAsync);
        hub.On<MeetingRingSoundingDto>(MeetingRingEvents.Sounding, OnMeetingRingSounding);
        hub.On<MeetingRingAnsweredDto>(MeetingRingEvents.Answered, a => MeetingRingAnswered?.Invoke(a));
        hub.Reconnected += _ => LoadMeetingRingsAsync();
        if (!_ringWatched)
        {
            _ringWatched = true;
            // A real call wins: the ring becomes the notification it already is. Signed out: nothing rings on.
            StateChanged += () => { if (MeetingRing is not null && (HasLiveCall || !_auth.IsAuthenticated)) _ = CloseMeetingRingAsync("missed", silence: !HasLiveCall); };
            _auth.On<Guid>(RealtimeEvents.MeetingChanged, OnMeetingChanged);
        }
        _ = LoadMeetingRingsAsync();
    }

    internal async Task OnMeetingRingEndedAsync(MeetingRingEndedDto e)
    {
        if (MeetingRing?.MeetingId == e.MeetingId) await CloseMeetingRingAsync(e.Reason);
        MeetingRingSettled?.Invoke(e.MeetingId);
    }

    internal void OnMeetingRingSounding(MeetingRingSoundingDto word) => _ringSound?.Heard(word);

    /// Opened or reconnected while it rings.
    private async Task LoadMeetingRingsAsync()
    {
        try { if (await _auth.GetAsync<List<MeetingRingDto>>("/api/meeting-rooms/rings") is { Count: > 0 } live) await ShowMeetingRingAsync(live[0]); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException) { }
    }

    /// Empty = several meetings at once (a whole series): the one that rings may be among them.
    internal void OnMeetingChanged(Guid id)
    {
        if (MeetingRing is { } ring && (id == Guid.Empty || ring.MeetingId == id)) _ = RecheckMeetingRingAsync(ring.MeetingId);
    }

    /// Cancelled, or I was taken off it: the server no longer lists the ring.
    private async Task RecheckMeetingRingAsync(Guid meetingId)
    {
        try
        {
            var r = await _auth.GetResultAsync<List<MeetingRingDto>>("/api/meeting-rooms/rings");
            if (r.Value is { } live && live.All(x => x.MeetingId != meetingId) && MeetingRing?.MeetingId == meetingId) await CloseMeetingRingAsync("gone");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException) { }
    }

    internal async Task ShowMeetingRingAsync(MeetingRingDto ring)
    {
        if (ring.SecondsLeft <= 0 || HasLiveCall || InMeetingRoom?.Invoke() == true || MeetingRing?.RingId == ring.RingId) return;
        // A newer ring takes the card. The older one was missed, unless it is the same meeting ringing again.
        if (MeetingRing is { } older) await CloseMeetingRingAsync(older.MeetingId == ring.MeetingId ? "replaced" : "missed");
        MeetingRing = ring;
        _ringTimer?.Cancel();
        var timer = _ringTimer = new CancellationTokenSource();
        StateChanged?.Invoke();
        RingSound.Start(ring.RingId);
        _ = ExpireAsync(ring, timer.Token);
    }

    private async Task ExpireAsync(MeetingRingDto ring, CancellationToken stop)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(ring.SecondsLeft, 60)), stop); }
        catch (TaskCanceledException) { return; }
        if (MeetingRing?.RingId == ring.RingId) await CloseMeetingRingAsync("missed");
    }

    /// <paramref name="silence"/> false: a call is ringing or talking now, its own tones stay.
    private async Task CloseMeetingRingAsync(string reason, bool silence = true)
    {
        if (MeetingRing is not { } ring) return;
        MeetingRing = null;
        _ringSound?.End();
        _ringTimer?.Cancel();
        if (silence) try { await _js.InvokeVoidAsync("ipopAudio.stopAudioTones"); } catch (JSException) { }
        MeetingRingClosed?.Invoke(ring, reason);
        StateChanged?.Invoke();
    }

    /// Join or Decline on the card. The card closes at once; the server tells my other devices (and, for a no, who invited me).
    public async Task AnswerMeetingRingAsync(bool join)
    {
        if (MeetingRing is not { } ring) return;
        await CloseMeetingRingAsync(join ? MeetingRingEvents.Joined : MeetingRingEvents.Declined);
        try { using var _ = await _auth.SendAsync(HttpMethod.Post, $"/api/meeting-rooms/meetings/{ring.MeetingId}/ring/answer", new { action = join ? "join" : "decline" }); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
    }
}
