using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using IPop.Application.Calls;
using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// <summary>
/// Group calls (Kind "group"): media over the LiveKit SFU through window.ipopGroupCall
/// (js/livekit-call.js). A decline or hang-up only affects me; the server ends the call when
/// the last participant leaves. Every change to a chat group's call is also published through
/// <see cref="GroupCallChanged"/> so the chat banner can show "Panggilan grup sedang berlangsung".
/// </summary>
public partial class CallState
{
    private Guid? _groupMediaCallId;
    private readonly SemaphoreSlim _groupGate = new(1, 1);
    private CancellationTokenSource? _groupRingCts;

    /// Live group calls by chat group (from hub broadcasts / banner fetches).
    private readonly Dictionary<Guid, CallRoomDto> _groupCalls = [];

    /// The current call runs on LiveKit with group semantics: a chat-group call or an ad-hoc
    /// call (a 1:1 someone added a person to).
    public bool IsGroup => CallKind.IsLiveKit(Current?.Kind);

    /// The call the native Android app is in call mode for (window.ipopNative: call audio route, "on a call"
    /// notification, volume keys on the call stream). One callStarted per call: an upgrade 1:1 -> LiveKit or a
    /// rejoin of the same call keeps it; callEnded clears it.
    private Guid? _nativeCallId;

    /// The call's media is really up: tell the native app once per call (no-op in a browser).
    private async Task NativeCallStartedAsync(CallRoomDto room, string name)
    {
        if (_nativeCallId == room.Id) return;
        _nativeCallId = room.Id;
        try { await _js.InvokeVoidAsync("ipopNative.callStarted", name); } catch (JSException) { }
    }

    /// After the media is closed. Always sent (a reloaded page may not know the app is still in call mode); the
    /// callers run only when no other call is live, and a Meeting Room never overlaps a call (MediaStarting).
    private async Task NativeCallEndedAsync()
    {
        _nativeCallId = null;
        try { await _js.InvokeVoidAsync("ipopNative.callEnded"); } catch (JSException) { }
    }

    private static string GroupCallName(CallRoomDto room) =>
        room.Title is { Length: > 0 } t ? t : room.Kind == CallKind.AdHoc ? "Call" : "Group call";

    /// An ad-hoc multi-party call (no chat group behind it).
    public bool IsAdHoc => Current?.Kind == CallKind.AdHoc;

    /// Group name for the ring card and call window; ad-hoc calls list the other people.
    public string GroupName => IsAdHoc ? AdHocName(Current!)
        : string.IsNullOrWhiteSpace(Current?.Title) ? "Group call" : Current!.Title!;

    /// "Call with Jason, Beny, +1": everyone but me who is in or being called into the call.
    private string AdHocName(CallRoomDto room)
    {
        var names = room.Participants
            .Where(p => !IsMe(p) && p.Status is CallParticipantStatus.Accepted or CallParticipantStatus.Invited)
            .Select(p => FirstNameOf(p.Name)).ToList();
        if (names.Count == 0) return "Call";
        var shown = string.Join(", ", names.Take(2));
        return names.Count > 2 ? $"Call with {shown}, +{names.Count - 2}" : $"Call with {shown}";
    }

    /// Ring text for someone added to a running call: "Beny invited you to a call with Jason"
    /// or "Beny invited you to ICT IPOP call". Null for an ordinary ring.
    public string? InviteLine
    {
        get
        {
            if (Current is not { } room || ActiveMe is not { InvitedById: { } by } me) return null;
            var inviter = FirstNameOf(room.Participants.FirstOrDefault(p => p.UserId == by)?.Name ?? "Someone");
            if (room.Kind == CallKind.Group)
                return $"{inviter} invited you to {GroupName} call";
            var others = room.Participants
                .Where(p => p.UserId != me.UserId && p.UserId != by && p.Status == CallParticipantStatus.Accepted)
                .Select(p => FirstNameOf(p.Name)).ToList();
            return others.Count == 0 ? $"{inviter} invited you to a call"
                : $"{inviter} invited you to a call with {string.Join(", ", others.Take(3))}{(others.Count > 3 ? $", +{others.Count - 3}" : "")}";
        }
    }

    /// When my ring started: my own invite time (people added later ring in full), else the call start.
    public static DateTime RingStart(CallRoomDto room, CallParticipantDto? p) =>
        DateTime.SpecifyKind(p is { Status: CallParticipantStatus.Invited, InvitedById: not null, JoinedAt: { } at } ? at : room.StartedAt, DateTimeKind.Utc);

    /// The participant is still being rung (invited, inside their ring window).
    public bool IsRinging(CallParticipantDto p) =>
        Current is { } room && p.Status == CallParticipantStatus.Invited
        && DateTime.UtcNow - RingStart(room, p) < TimeSpan.FromSeconds(RingTimeoutSeconds);

    private static string FirstNameOf(string name) => IPop.Application.PersonName.Short(name) is { Length: > 0 } s ? s : name;

    /// "Add person": ring a directory user into the current call. Null on success, else the error
    /// to show. Adding to a 1:1 call switches it to LiveKit (the response carries my token).
    /// key: the person's user id (a NIK still works for an older caller); it travels as "nik" for contract compatibility.
    public async Task<string?> InviteAsync(string key)
    {
        if (Current is not { } room || IsMeeting) return "There is no call to add people to.";
        try
        {
            using var res = await _auth.SendAsync(HttpMethod.Post, $"/api/calls/{room.Id}/invite", new { nik = key });
            if (!res.IsSuccessStatusCode)
            {
                try
                {
                    var err = await res.Content.ReadFromJsonAsync<CallApiError>();
                    if (!string.IsNullOrWhiteSpace(err?.Message)) return err.Message;
                }
                catch (JsonException) { }
                return res.StatusCode == HttpStatusCode.ServiceUnavailable
                    ? "Adding people is not available: the call media server is not configured."
                    : $"Could not add that person ({(int)res.StatusCode}).";
            }
            var after = await res.Content.ReadFromJsonAsync<CallRoomDto>();
            if (after is not null && Current?.Id == after.Id) await HandleCallRoomChangedAsync(after);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            return "The call server could not be reached.";
        }
    }

    /// My P2P 1:1 call became an ad-hoc LiveKit call: drop the peer connection and join the
    /// LiveKit room with a fresh token (a short audio gap). Current switches to the ad-hoc room
    /// first, so later updates take the group path and this never runs twice for one call.
    private async Task UpgradeToLiveKitAsync(CallRoomDto room)
    {
        await _groupGate.WaitAsync();
        try { await UpgradeToLiveKitCoreAsync(room); }
        finally { _groupGate.Release(); }
    }

    private async Task UpgradeToLiveKitCoreAsync(CallRoomDto room)
    {
        var wasMuted = ActiveMe?.IsMuted == true;
        await StopVideoForGroupAsync(room.Id);   // group calls are audio only: the camera closes, the screen says why
        Current = room;
        _webRtcActiveCallId = null;
        _peerConnection = null;
        _peerCallId = null;
        WebRtcState = "connecting";
        StateChanged?.Invoke();
        try { await _js.InvokeVoidAsync("ipopAudio.endCall", true); } catch (JSException) { }   // same call: keep the devices

        var joined = room;
        if (string.IsNullOrEmpty(room.LiveKitToken))
        {
            try
            {
                using var res = await _auth.SendAsync(HttpMethod.Post, $"/api/calls/{room.Id}/join");
                joined = res.IsSuccessStatusCode ? await res.Content.ReadFromJsonAsync<CallRoomDto>() ?? room : room;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException) { }
        }
        if (Current?.Id != room.Id) return; // ended meanwhile
        if (string.IsNullOrEmpty(joined.LiveKitUrl) || string.IsNullOrEmpty(joined.LiveKitToken))
        {
            WebRtcState = "failed";
            LastError = "Could not switch the call to multi-party audio.";
            await NativeCallEndedAsync();   // the P2P media is already closed
            StateChanged?.Invoke();
            return;
        }
        Current = Current with { LiveKitUrl = joined.LiveKitUrl, LiveKitToken = joined.LiveKitToken, LiveKitRoom = joined.LiveKitRoom };
        _groupMediaCallId = room.Id;
        _selfRef ??= DotNetObjectReference.Create(this);
        try
        {
            var ok = await _js.InvokeAsync<bool>("ipopGroupCall.join", joined.LiveKitUrl, joined.LiveKitToken, _selfRef);
            if (!ok) { WebRtcState = "failed"; await NativeCallEndedAsync(); }
            else
            {
                await NativeCallStartedAsync(room, GroupCallName(room));   // same call id as the 1:1: no second callStarted
                if (wasMuted) await _js.InvokeVoidAsync("ipopGroupCall.setMuted", true);
            }
            StartHeartbeat(room.Id);
        }
        catch (JSException ex)
        {
            WebRtcState = "failed";
            LastError = "Could not switch the call to multi-party audio: " + ex.Message;
            await NativeCallEndedAsync();
        }
        StateChanged?.Invoke();
    }

    /// After a refresh or a dropped connection: back into the same LiveKit room. /join hands out
    /// a fresh token (and re-accepts me if the server already counted me as left); mute is kept.
    private async Task RejoinGroupAsync(CallRoomDto room)
    {
        if (!await _groupGate.WaitAsync(0)) return;
        try
        {
            var wasMuted = room.Participants.FirstOrDefault(IsMe)?.IsMuted == true;
            Current = room;
            LastError = null;
            LastEndReason = null;
            WebRtcState = "reconnecting";
            StateChanged?.Invoke();
            using var res = await _auth.SendAsync(HttpMethod.Post, $"/api/calls/{room.Id}/join");
            var joined = res.IsSuccessStatusCode ? await res.Content.ReadFromJsonAsync<CallRoomDto>() : null;
            if (joined is null || string.IsNullOrEmpty(joined.LiveKitUrl) || string.IsNullOrEmpty(joined.LiveKitToken))
            {
                await HandleCallEndedAsync(room.Kind == CallKind.AdHoc ? "Call ended" : "Group call ended");
                return;
            }
            Current = joined;
            TrackGroupCall(joined);
            _groupMediaCallId = joined.Id;
            _selfRef ??= DotNetObjectReference.Create(this);
            var ok = await _js.InvokeAsync<bool>("ipopGroupCall.join", joined.LiveKitUrl, joined.LiveKitToken, _selfRef);
            StartHeartbeat(joined.Id);
            if (!ok) WebRtcState = "failed";   // still in the call (retries / Leave end it): call mode stays
            else await NativeCallStartedAsync(joined, GroupCallName(joined));   // no-op unless the page was reloaded
            if (ok && wasMuted)
            {
                await _js.InvokeVoidAsync("ipopGroupCall.setMuted", true);
                if (joined.Participants.FirstOrDefault(IsMe)?.IsMuted != true)
                    await SignalAsync(joined.Id, "update", muted: true);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or JSException)
        {
            WebRtcState = "failed";
            LastError = "Couldn't reconnect the call: " + ex.Message;
        }
        finally
        {
            _groupGate.Release();
        }
        StateChanged?.Invoke();
    }

    /// I am connected (accepted) in the current group call.
    public bool IsInGroupCall =>
        IsGroup && HasLiveCall && ActiveMe?.Status == CallParticipantStatus.Accepted;

    /// LiveKit participants keyed by identity (the user id; see MediaKey): speaking / muted / level.
    public IReadOnlyDictionary<string, GroupMediaParticipant> GroupMedia => _groupMedia;
    private Dictionary<string, GroupMediaParticipant> _groupMedia = [];

    /// Group participants currently in the call (accepted), from the server state.
    public int GroupJoinedCount =>
        Current?.Participants.Count(p => p.Status == CallParticipantStatus.Accepted) ?? 0;

    /// A chat group's call changed (started, someone joined/left, ended). Argument: chat room id.
    public event Action<Guid>? GroupCallChanged;

    /// The chat group's live call, if known (hub-updated; call <see cref="FetchGroupCallAsync"/> once on open).
    public CallRoomDto? GroupCallFor(Guid chatRoomId) =>
        _groupCalls.TryGetValue(chatRoomId, out var r) && r.Status is CallStatus.Ringing or CallStatus.Active ? r : null;

    public async Task<CallRoomDto?> FetchGroupCallAsync(Guid chatRoomId)
    {
        try
        {
            using var res = await _auth.SendAsync(HttpMethod.Get, $"/api/calls/group/{chatRoomId}/active");
            if (!res.IsSuccessStatusCode) return null;
            var text = await res.Content.ReadAsStringAsync();
            var room = string.IsNullOrWhiteSpace(text) || text == "null"
                ? null
                : JsonSerializer.Deserialize<CallRoomDto>(text, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (room is null) _groupCalls.Remove(chatRoomId);
            else _groupCalls[chatRoomId] = room;
            GroupCallChanged?.Invoke(chatRoomId);
            return room;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            return null;
        }
    }

    /// Start (or join the live) call of a chat group.
    public Task<CallRoomDto?> StartGroupAsync(Guid chatRoomId) =>
        EnterGroupAsync($"/api/calls/group/{chatRoomId}");

    /// Join a group call: accept its ring, or late join from the chat banner.
    public Task<CallRoomDto?> JoinGroupAsync(Guid callId) =>
        EnterGroupAsync($"/api/calls/{callId}/join");

    private async Task<CallRoomDto?> EnterGroupAsync(string url)
    {
        if (PracticeCall?.Invoke("") == true) return null;
        if (HasLiveCall && !(IsGroup && ActiveMe?.Status == CallParticipantStatus.Invited))
        {
            LastError = "Another call is still in progress.";
            StateChanged?.Invoke();
            return null;
        }
        if (!await _groupGate.WaitAsync(0)) return null;
        try
        {
            await RaiseMediaStartingAsync();
            await _js.InvokeVoidAsync("ipopAudio.stopAudioTones");
            using var res = await _auth.SendAsync(HttpMethod.Post, url);
            if (!res.IsSuccessStatusCode)
            {
                try
                {
                    var err = await res.Content.ReadFromJsonAsync<CallApiError>();
                    LastError = err?.Message ?? $"Server returned {(int)res.StatusCode}";
                }
                catch { LastError = $"Server returned {(int)res.StatusCode}"; }
                if (IsGroup && ActiveMe?.Status == CallParticipantStatus.Invited) Current = null;
                StateChanged?.Invoke();
                return null;
            }
            var room = await res.Content.ReadFromJsonAsync<CallRoomDto>();
            if (room is null) return null;
            LastError = null;
            Current = room;
            TrackGroupCall(room);
            CancelGroupRing();
            StateChanged?.Invoke();

            if (!string.IsNullOrEmpty(room.LiveKitUrl) && !string.IsNullOrEmpty(room.LiveKitToken))
            {
                _groupMediaCallId = room.Id;
                _selfRef ??= DotNetObjectReference.Create(this);
                WebRtcState = "connecting";
                StateChanged?.Invoke();
                var ok = await _js.InvokeAsync<bool>("ipopGroupCall.join", room.LiveKitUrl, room.LiveKitToken, _selfRef);
                if (!ok) WebRtcState = "failed";
                else await NativeCallStartedAsync(room, GroupCallName(room));
                StartHeartbeat(room.Id);
            }
            else
            {
                WebRtcState = "failed";
                LastError = "The group call media server isn't available.";
            }
            StateChanged?.Invoke();
            return Current;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or JSException)
        {
            LastError = "Group call failed: " + ex.Message;
            StateChanged?.Invoke();
            return null;
        }
        finally
        {
            _groupGate.Release();
        }
    }

    private async Task<CallRoomDto?> DeclineGroupAsync()
    {
        var id = Current!.Id;
        CancelGroupRing();
        await _js.InvokeVoidAsync("ipopAudio.stopAudioTones");
        Current = null;
        StateChanged?.Invoke();
        try { using var _ = await _auth.SendAsync(HttpMethod.Post, "/api/calls/signal", new { callId = id, action = "decline" }); }
        catch (HttpRequestException) { }
        return null;
    }

    private async Task<CallRoomDto?> LeaveGroupAsync()
    {
        if (IsMeeting) return await LeaveMeetingAsync();
        var room = Current!;
        await LeaveGroupMediaAsync();
        await NativeCallEndedAsync();   // media closed first, like HandleCallEndedAsync
        StopHeartbeat();
        Current = null;
        WebRtcState = null;
        _groupMedia = [];
        var left = room.Kind == CallKind.AdHoc ? "Left the call" : "Left the group call";
        LastEndReason = room.EstablishedAt is { } est
            ? $"{left} · {FormatDuration(DateTime.UtcNow - DateTime.SpecifyKind(est, DateTimeKind.Utc))}"
            : left;
        StateChanged?.Invoke();
        try
        {
            using var res = await _auth.SendAsync(HttpMethod.Post, "/api/calls/signal", new { callId = room.Id, action = "leave" });
            if (res.IsSuccessStatusCode && await res.Content.ReadFromJsonAsync<CallRoomDto>() is { } after)
                TrackGroupCall(after);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException) { }
        try { await _js.InvokeVoidAsync("ipopAudio.playEndTone"); } catch (JSException) { }
        CallEnded?.Invoke();
        await PromoteWaitingAsync();
        return null;
    }

    private async Task LeaveGroupMediaAsync()
    {
        _groupMediaCallId = null;
        try { await _js.InvokeVoidAsync("ipopGroupCall.leave"); } catch (JSException) { }
    }

    private void TrackGroupCall(CallRoomDto room)
    {
        if (room.ChatRoomId is not { } chatId) return;
        if (room.Status is CallStatus.Ringing or CallStatus.Active) _groupCalls[chatId] = room;
        else _groupCalls.Remove(chatId);
        GroupCallChanged?.Invoke(chatId);
    }

    /// Hub/REST update of a group call.
    private async Task HandleGroupRoomAsync(CallRoomDto room)
    {
        TrackGroupCall(room);
        var me = room.Participants.FirstOrDefault(IsMe);
        var live = room.Status is CallStatus.Ringing or CallStatus.Active;

        if (Current?.Id == room.Id)
        {
            if (!live)
            {
                // Server closed it (last one left, ring timeout, or I dropped).
                if (IsInGroupCall || _groupMediaCallId == room.Id)
                    await HandleCallEndedAsync(room.Status == CallStatus.Missed
                        ? "No one joined"
                        : room.EstablishedAt is { } est && room.EndedAt is { } end
                            ? $"{(room.Kind == CallKind.AdHoc ? "Call ended" : "Group call ended")} · {FormatDuration(end - est)}"
                            : room.Kind == CallKind.AdHoc ? "Call ended" : "Group call ended");
                else
                {
                    CancelGroupRing();
                    await _js.InvokeVoidAsync("ipopAudio.stopAudioTones");
                    Current = null;
                    StateChanged?.Invoke();
                }
                return;
            }
            // Keep my token/url from the join response; only the room state changes.
            Current = room with { LiveKitUrl = Current.LiveKitUrl, LiveKitToken = Current.LiveKitToken, LiveKitRoom = Current.LiveKitRoom };
            if (me?.Status is CallParticipantStatus.Declined or CallParticipantStatus.Left && _groupMediaCallId != room.Id)
            {
                // Declined / left from another tab.
                CancelGroupRing();
                await _js.InvokeVoidAsync("ipopAudio.stopAudioTones");
                Current = null;
            }
            StateChanged?.Invoke();
            return;
        }

        // Someone else's view of a call I'm not showing: ring me if I'm invited and it's fresh.
        if (live && !HasLiveCall && me?.Status == CallParticipantStatus.Invited
            && DateTime.UtcNow - RingStart(room, me) < TimeSpan.FromSeconds(RingTimeoutSeconds))
        {
            Current = room;
            LastError = null;
            if (!_auth.IsBusy) await _js.InvokeVoidAsync("ipopAudio.playRingtone");
            ScheduleGroupRingStop(room);
            StateChanged?.Invoke();
        }
    }

    /// The group ring stops after the ring window; the call itself may go on (join via the banner).
    private void ScheduleGroupRingStop(CallRoomDto room)
    {
        CancelGroupRing();
        _groupRingCts = new CancellationTokenSource();
        var token = _groupRingCts.Token;
        var left = TimeSpan.FromSeconds(RingTimeoutSeconds)
            - (DateTime.UtcNow - RingStart(room, room.Participants.FirstOrDefault(IsMe)));
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        _ = Task.Delay(left, token).ContinueWith(async t =>
        {
            if (t.IsCanceled) return;
            if (Current?.Id == room.Id && ActiveMe?.Status == CallParticipantStatus.Invited)
            {
                try { await _js.InvokeVoidAsync("ipopAudio.stopAudioTones"); } catch (JSException) { }
                Current = null;
                LastEndReason = room.Kind == CallKind.AdHoc ? "Missed call" : $"Missed group call · {room.Title}";
                StateChanged?.Invoke();
            }
        }, TaskScheduler.Default);
    }

    private void CancelGroupRing()
    {
        _groupRingCts?.Cancel();
        _groupRingCts?.Dispose();
        _groupRingCts = null;
    }

    // ── callbacks from js/livekit-call.js ──

    [JSInvokable]
    public void OnGroupConnectionState(string state)
    {
        if (!IsGroup) return;
        if (state == "disconnected" && !IsMeeting && Current is { } room && _groupMediaCallId == room.Id)
        {
            // LiveKit gave up on its own reconnect: go back in with a fresh token while the call lives.
            WebRtcState = "reconnecting";
            StateChanged?.Invoke();
            _ = RetryGroupMediaAsync(room.Id);
            return;
        }
        // A meeting does not reconnect: the room was closed or I was removed, so the media is gone.
        if (state == "disconnected" && IsMeeting && _nativeCallId == Current!.Id) _ = NativeCallEndedAsync();
        WebRtcState = state switch { "disconnected" => "failed", _ => state };
        if (state == "connected") LastError = null;
        if (state == "disconnected") LastError = "Disconnected from the group call media server.";
        StateChanged?.Invoke();
    }

    private int _groupRetrying;

    /// A few tries with backoff; stops as soon as the call ends or I leave.
    private async Task RetryGroupMediaAsync(Guid callId)
    {
        if (Interlocked.Exchange(ref _groupRetrying, 1) == 1) return;
        try
        {
            foreach (var wait in new[] { 1, 3, 5, 10, 20 })
            {
                await Task.Delay(TimeSpan.FromSeconds(wait));
                if (Current?.Id != callId || _groupMediaCallId != callId) return;
                CallRoomDto? room = null;
                try
                {
                    using var res = await _auth.SendAsync(HttpMethod.Get, $"/api/calls/{callId}");
                    if (res.StatusCode == HttpStatusCode.NotFound) { await HandleCallEndedAsync(); return; }
                    if (res.IsSuccessStatusCode) room = await res.Content.ReadFromJsonAsync<CallRoomDto>();
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException) { continue; }
                if (room is null) continue;
                if (room.Status is not (CallStatus.Ringing or CallStatus.Active)) { await HandleGroupRoomAsync(room); return; }
                await RejoinGroupAsync(room);
                if (WebRtcState == "connected" || await _js.InvokeAsync<bool>("ipopGroupCall.isConnected")) return;
            }
            if (Current?.Id == callId)
            {
                WebRtcState = "failed";
                LastError = "Disconnected from the group call media server.";
                StateChanged?.Invoke();
            }
        }
        finally { Interlocked.Exchange(ref _groupRetrying, 0); }
    }

    [JSInvokable]
    public void OnGroupParticipants(List<GroupMediaParticipant> list)
    {
        _groupMedia = list.GroupBy(p => p.Identity).ToDictionary(g => g.Key, g => g.First());
        if (IsMeeting) SyncMeetingParticipants(list);
        StateChanged?.Invoke();
    }

    [JSInvokable]
    public void OnGroupError(string message)
    {
        LastError = message;
        StateChanged?.Invoke();
    }
}

/// One LiveKit participant as reported by livekit-call.js (identity = the user id; a NIK in a scheduled meeting until its server sends ids).
public record GroupMediaParticipant(string Identity, string Name, bool IsLocal, bool Speaking, bool Muted, double Level);
