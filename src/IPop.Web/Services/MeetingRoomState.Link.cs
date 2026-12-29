using System.Net.Http.Json;
using System.Text.Json;
using IPop.Application.MeetingRooms;

namespace IPop.Web.Services;

/// Meeting rooms 10: join by Meeting ID + passcode, the organizer's host controls (Lock room, Change passcode) and the
/// per-meeting link. The server decides; this only asks and shows.
public sealed partial class MeetingRoomState
{
    /// The current booking's 9-digit Meeting ID, for the organizer and invitees (same rule as <see cref="RoomPassword"/>).
    public string? MeetingCode { get; private set; }

    /// Lock room is on (room metadata). Everyone in the room sees it; only the organizer can change it.
    public bool Locked => Booking?.LockedAt is not null;

    /// Joins through POST /api/meeting-rooms/links/join. Errors as <see cref="JoinAsync"/>, plus a link state that is not
    /// "ready" (early, ended, cancelled, locked, old_passcode) and "wrong" / "too_many_attempts".
    public Task<(string? Error, IReadOnlyList<string> Suggestions)> JoinByLinkAsync(string key, string code, string passcode) =>
        JoinCoreAsync(key, () => auth.SendAsync(HttpMethod.Post, "/api/meeting-rooms/links/join", new { code, passcode }));

    /// Result of POST /links/open: the link, or "wrong" (TriesLeft), "not_invited" (taken off the meeting), "too_many_attempts" (RetryAfter seconds), "failed".
    public record LinkCheck(MeetingLinkDto? Link, string? Error, int TriesLeft = 0, int RetryAfter = 0);

    private static readonly JsonSerializerOptions LinkJson = new(JsonSerializerDefaults.Web);

    public async Task<LinkCheck> OpenLinkAsync(string code, string passcode)
    {
        try
        {
            var res = await auth.SendAsync(HttpMethod.Post, "/api/meeting-rooms/links/open", new { code, passcode });
            if (res.IsSuccessStatusCode)
                return await res.Content.ReadFromJsonAsync<MeetingLinkDto>(LinkJson) is { } link ? new(link, null) : new(null, "failed");
            var body = await res.Content.ReadFromJsonAsync<JsonElement>();
            static int Int(JsonElement o, string n) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(n, out var v) && v.TryGetInt32(out var i) ? i : 0;
            return res.StatusCode switch
            {
                System.Net.HttpStatusCode.TooManyRequests => new(null, "too_many_attempts", 0, Math.Max(1, Int(body, "retryAfter"))),
                System.Net.HttpStatusCode.Forbidden when body.ValueKind == JsonValueKind.Object && body.TryGetProperty("code", out var c)
                    && c.ValueKind == JsonValueKind.String && c.GetString() == "not_invited" => new(null, "not_invited"),
                System.Net.HttpStatusCode.Forbidden => new(null, "wrong", Int(body, "triesLeft")),
                _ => new(null, "failed"),
            };
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException or NotSupportedException)
        {
            return new(null, "failed");
        }
    }

    /// A meeting I'm invited to, by its id. Errors: "not_found", "not_invited" (taken off), "password_required" (not invited), "failed".
    public async Task<LinkCheck> OpenMeetingAsync(Guid meetingId)
    {
        try
        {
            using var res = await auth.SendAsync(HttpMethod.Post, $"/api/meeting-rooms/meetings/{meetingId}/open");
            if (res.IsSuccessStatusCode)
                return await res.Content.ReadFromJsonAsync<MeetingLinkDto>(LinkJson) is { } link ? new(link, null) : new(null, "failed");
            if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return new(null, "not_found");
            return new(null, await ReadCodeAsync(res) is var code && code is "not_invited" or "password_required" ? code : "failed");
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException or NotSupportedException) { return new(null, "failed"); }
    }

    /// Joins that meeting, never another one in the same room. Errors as <see cref="JoinByLinkAsync"/>.
    public Task<(string? Error, IReadOnlyList<string> Suggestions)> JoinMeetingAsync(string key, Guid meetingId) =>
        JoinCoreAsync(key, () => auth.SendAsync(HttpMethod.Post, $"/api/meeting-rooms/meetings/{meetingId}/join"));

    private sealed record MineAnswer(Guid? MeetingId);

    /// My own meeting in a room, running or within the hour (null: none, or no answer).
    public async Task<Guid?> MineInRoomAsync(string key)
    {
        try { return (await auth.GetResultAsync<MineAnswer>($"/api/meeting-rooms/{Uri.EscapeDataString(key)}/mine")).Value?.MeetingId; }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException) { return null; }
    }

    /// Organizer: Lock room on/off. Null = done; else "not_running" | "forbidden" | "failed".
    public async Task<string?> SetLockAsync(bool locked)
    {
        if (Booking is not { MeetingId: var id } || id == Guid.Empty) return "failed";
        try
        {
            var res = await auth.SendAsync(HttpMethod.Put, $"/api/meeting-rooms/meetings/{id}/lock", new { locked });
            if (!res.IsSuccessStatusCode) return await ReadCodeAsync(res) ?? "failed";
            // The metadata follows within a moment; show it now.
            if (Booking?.MeetingId == id)
            {
                Booking = Booking with { LockedAt = locked ? (Booking.LockedAt ?? DateTime.UtcNow) : null, LockedBy = locked ? Booking.LockedBy : null };
                Raise();
            }
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return "failed"; }
    }

    /// Organizer: a new passcode (the old link stops working; people inside stay). Null = done.
    public async Task<string?> ChangePasscodeAsync()
    {
        if (Booking is not { MeetingId: var id } || id == Guid.Empty) return "failed";
        var (error, next) = await ChangePasscodeAsync(auth, id);
        if (next is not null && Booking?.MeetingId == id) { RoomPassword = next; Raise(); }
        return error;
    }

    /// POST /api/meetings/{id}/room-password (also used by the booking detail). (null, new passcode) or (code, null).
    public static async Task<(string? Error, string? Passcode)> ChangePasscodeAsync(AuthState auth, Guid meetingId)
    {
        try
        {
            var res = await auth.SendAsync(HttpMethod.Post, $"/api/meetings/{meetingId}/room-password");
            if (!res.IsSuccessStatusCode) return (await ReadCodeAsync(res) ?? "failed", null);
            var body = await res.Content.ReadFromJsonAsync<JsonElement>();
            return body.ValueKind == JsonValueKind.Object && body.TryGetProperty("password", out var p) && p.GetString() is { Length: 6 } pc
                ? (null, pc) : ("failed", null);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException or NotSupportedException) { return ("failed", null); }
    }

    /// "Room locked. …" / "Room unlocked." for everyone inside, once per change (not on join).
    private void NoticeLockChange(BookingInfo? was, BookingInfo? now)
    {
        if (was is null || now is null || was.MeetingId != now.MeetingId) return;
        var (a, b) = (was.LockedAt is not null, now.LockedAt is not null);
        if (a != b) Notice?.Invoke(b ? "room_locked" : "room_unlocked", now.LockedBy);
    }
}
