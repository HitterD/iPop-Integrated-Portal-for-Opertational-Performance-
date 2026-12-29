using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using IPop.Application.Calls;
using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// <summary>
/// Scheduled meetings (Calls › Scheduled) join the same LiveKit client and call window as group
/// calls. There is no server CallRoom for a meeting: <see cref="JoinMeetingAsync"/> fetches the
/// room token from /api/meetings/join/{room} and synthesises a group-kind <see cref="CallRoomDto"/>
/// whose participant list is rebuilt from what LiveKit reports, so GlobalCallOverlay renders its
/// grid (speaking rings, mute, leave) unchanged. Mute and leave stay local — nothing to signal.
/// </summary>
public partial class CallState
{
    private Guid? _meetingId;

    /// The live call on screen is a scheduled meeting (not a chat-group call).
    public bool IsMeeting => _meetingId is { } id && Current?.Id == id;

    public async Task<bool> JoinMeetingAsync(string roomName)
    {
        if (HasLiveCall)
        {
            if (IsMeeting && Current!.LiveKitRoom == roomName) return true;
            LastError = "Another call is still in progress.";
            StateChanged?.Invoke();
            return false;
        }
        if (!await _groupGate.WaitAsync(0)) return false;
        try
        {
            await RaiseMediaStartingAsync();
            using var res = await _auth.SendAsync(HttpMethod.Get, $"/api/meetings/join/{Uri.EscapeDataString(roomName)}");
            if (!res.IsSuccessStatusCode)
            {
                LastError = res.StatusCode switch
                {
                    HttpStatusCode.Forbidden => "You're not invited to this meeting.",
                    HttpStatusCode.Conflict => "This meeting was cancelled.",
                    HttpStatusCode.NotFound => "Meeting not found.",
                    _ => $"Couldn't open the meeting ({(int)res.StatusCode}).",
                };
                StateChanged?.Invoke();
                return false;
            }
            var join = await res.Content.ReadFromJsonAsync<MeetingJoinInfo>();
            if (join is null) return false;
            if (string.IsNullOrEmpty(join.LiveKitUrl) || string.IsNullOrEmpty(join.LiveKitToken))
            {
                LastError = "The meeting media server isn't configured.";
                StateChanged?.Invoke();
                return false;
            }

            var me = _auth.Me ?? await _auth.LoadMeAsync();
            var now = DateTime.UtcNow;
            _meetingId = join.MeetingId;
            _groupMediaCallId = join.MeetingId;
            _groupMedia = [];
            LastError = null;
            LastEndReason = null;
            Current = new CallRoomDto(join.MeetingId, CallKind.Group, CallStatus.Active, null, Guid.Empty, now, now, null, null,
                [new CallParticipantDto(me?.UserId ?? Guid.Empty, me?.Nik ?? "", me?.Name ?? "You", CallParticipantStatus.Accepted, false, false, null)],
                join.LiveKitUrl, join.LiveKitToken, null, join.Title, null, null, join.RoomName);
            WebRtcState = "connecting";
            StateChanged?.Invoke();

            await _js.InvokeVoidAsync("ipopAudio.stopAudioTones");
            _selfRef ??= DotNetObjectReference.Create(this);
            var ok = await _js.InvokeAsync<bool>("ipopGroupCall.join", join.LiveKitUrl, join.LiveKitToken, _selfRef);
            if (ok) _ = TellMeetingEnteredAsync(join.MeetingId);
            if (!ok) WebRtcState = "failed";
            else if (Current is { } live && live.Id == join.MeetingId) await NativeCallStartedAsync(live, join.Title);   // Android: call mode
            StateChanged?.Invoke();
            return ok;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or JSException)
        {
            LastError = "Couldn't join the meeting: " + ex.Message;
            StateChanged?.Invoke();
            return false;
        }
        finally
        {
            _groupGate.Release();
        }
    }

    /// Connected to a meeting (room or voice): the server closes its invitation on all my devices, and takes "no answer yet" as yes.
    /// Asking for the token is not enough: the connection can still fail, and /meet asks for it just to show the title.
    internal async Task TellMeetingEnteredAsync(Guid meetingId)
    {
        try { using var _ = await _auth.SendAsync(HttpMethod.Post, $"/api/meeting-rooms/meetings/{meetingId}/entered"); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
    }

    private async Task<CallRoomDto?> LeaveMeetingAsync()
    {
        var room = Current!;
        await LeaveGroupMediaAsync();
        // Only if this meeting put the app in call mode (not after a failed join or a server disconnect already sent it).
        if (_nativeCallId == room.Id) await NativeCallEndedAsync();
        _meetingId = null;
        Current = null;
        WebRtcState = null;
        _groupMedia = [];
        LastEndReason = room.EstablishedAt is { } est
            ? $"Left the meeting · {FormatDuration(DateTime.UtcNow - DateTime.SpecifyKind(est, DateTimeKind.Utc))}"
            : "Left the meeting";
        StateChanged?.Invoke();
        try { await _js.InvokeVoidAsync("ipopAudio.playEndTone"); } catch (JSException) { }
        CallEnded?.Invoke();
        await PromoteWaitingAsync();
        return null;
    }

    private async Task ToggleMeetingMuteAsync()
    {
        var me = ActiveMe;
        var muted = !(me?.IsMuted ?? false);
        await _js.InvokeVoidAsync("ipopGroupCall.setMuted", muted);
        if (Current is { } room && me is not null)
            Current = room with { Participants = room.Participants.Select(p => IsMe(p) ? p with { IsMuted = muted } : p).ToList() };
        StateChanged?.Invoke();
    }

    /// The meeting's grid is whoever LiveKit says is in the room (me first).
    private void SyncMeetingParticipants(List<GroupMediaParticipant> list)
    {
        if (Current is not { } room) return;
        var me = ActiveMe;
        var people = new List<CallParticipantDto>();
        if (me is not null) people.Add(me);
        foreach (var p in list.Where(p => !p.IsLocal).GroupBy(p => p.Identity).Select(g => g.First()))
        {
            // Identity = user id (Calls, Meeting Rooms); an older meetings server still sends a NIK, which stays only a key.
            var row = Guid.TryParse(p.Identity, out var uid)
                ? new CallParticipantDto(uid, null, p.Name, CallParticipantStatus.Accepted, p.Muted, false, null)
                : new CallParticipantDto(Guid.Empty, p.Identity, p.Name, CallParticipantStatus.Accepted, p.Muted, false, null);
            if (IsMe(row)) continue;
            people.Add(row with { Name = string.IsNullOrWhiteSpace(p.Name) ? "Participant" : p.Name });
        }
        Current = room with { Participants = people };
    }
}

/// GET /api/meetings/join/{room} (MeetingEndpoints.MeetingJoinDto).
public record MeetingJoinInfo(Guid MeetingId, string Title, string RoomName, string? ExternalLink, string? LiveKitUrl, string? LiveKitToken);
