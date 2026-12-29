using System.Text.Json;
using IPop.Application.MeetingRooms;
using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// A page reload throws everyone out of their meeting. This tab remembers which one it was (sessionStorage), so the page that
/// comes back can offer the way in again. Nothing secret is kept: the server decides again whether they may enter.
public sealed partial class MeetingRoomState
{
    private const string VisitKey = "ipop.meeting.visit.v1";
    public sealed record Visit(string Key, string Name, Guid MeetingId, string Me);

    /// Set by the overlay: asks before the meeting in this room is left for another one. Null (tests) = no question.
    public Func<string, Task<bool>>? ConfirmLeave { get; set; }

    private string? leaveAgreed;   // the room the user agreed to leave this one for

    /// May joining <paramref name="key"/> end the meeting I am in? Asks once: a page that has something to give up first (the prep
    /// screen's preview) calls it before the join, which then does not ask again.
    public async Task<bool> AgreeToLeaveAsync(string key)
    {
        if (Room is not { } here || here.Key == key || ConfirmLeave is not { } ask) return true;
        var yes = await ask(here.Name);
        leaveAgreed = yes ? key : null;
        return yes;
    }

    /// The connection dropped and LiveKit is getting it back.
    public bool Reconnecting => Room is not null && ConnectionState == "reconnecting";

    private static Guid? MeetingOf(MeetingRoomJoinDto room) =>
        room.LiveKitRoom.Length > 32 && Guid.TryParseExact(room.LiveKitRoom[^32..], "N", out var meeting) ? meeting : null;

    private Task RememberVisitAsync(MeetingRoomJoinDto room) =>
        MeetingOf(room) is { } meeting
            ? Quietly(() => js.InvokeVoidAsync("sessionStorage.setItem", VisitKey, JsonSerializer.Serialize(new Visit(room.Key, room.Name, meeting, room.Identity))).AsTask())
            : Task.CompletedTask;

    private Task ForgetVisitAsync() => Quietly(() => js.InvokeVoidAsync("sessionStorage.removeItem", VisitKey).AsTask());

    /// Moved out or disconnected. A page that is being reloaded says the same at its very end: it must not forget, and after three
    /// seconds it is gone.
    private async Task ForgetVisitLaterAsync()
    {
        await Task.Delay(ForgetAfter);
        if (Room is null) await ForgetVisitAsync();
    }
    internal static TimeSpan ForgetAfter { get; set; } = TimeSpan.FromSeconds(3);

    /// Once per page load: the meeting this tab was in, if it is still open to me. Null = nothing to offer.
    public async Task<Visit?> LostVisitAsync()
    {
        if (Room is not null) return null;
        // Only a real reload: a duplicated tab carries the same note while the first tab is still in the meeting.
        if (!await Quietly(() => js.InvokeAsync<bool>("ipopRooms.reloaded").AsTask()))
        {
            // Its copy of the note goes, or a later reload of this tab would offer the first tab's meeting.
            if (Room is null) await ForgetVisitAsync();
            return null;
        }
        var saved = await Quietly(() => js.InvokeAsync<string?>("sessionStorage.getItem", VisitKey).AsTask());
        if (string.IsNullOrEmpty(saved)) return null;
        await ForgetVisitAsync();
        Visit? visit;
        try { visit = JsonSerializer.Deserialize<Visit>(saved); }
        catch (JsonException) { return null; }
        if (visit is null || (auth.Me?.UserId is { } me && !visit.Me.Equals(me.ToString(), StringComparison.OrdinalIgnoreCase))) return null;
        return (await OpenMeetingAsync(visit.MeetingId)).Link is { State: MeetingLinkState.Ready } && Room is null ? visit : null;
    }
}
