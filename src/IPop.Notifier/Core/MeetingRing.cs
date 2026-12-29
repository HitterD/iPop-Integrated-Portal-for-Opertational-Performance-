using System.Text.Json;

namespace IPop.Notifier.Core;

/// "meetingRing" on /hubs/calls and one row of GET /api/meeting-rooms/rings. Pure file (compiled into IPop.Tests).
public sealed record MeetingRing(Guid RingId, Guid MeetingId, string Title, string? RoomKey, string? RoomName, Guid FromUserId,
    string? FromName, DateTime StartedAt, DateTime ExpiresAt, int People, double? SecondsLeft = null)
{
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(60);

    /// How long the card still rings, as the server counted it when it sent this: the PC's own clock is never
    /// compared (an office PC a minute off must not miss or stretch a 30-second ring).
    public TimeSpan Left()
    {
        var seconds = SecondsLeft ?? (ExpiresAt - StartedAt).TotalSeconds;
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 0, Longest.TotalSeconds));
    }

    /// The per-meeting join link (same shape the web and reminders use).
    public static string JoinPath(Guid meetingId) => $"/calls?tab=scheduled&meeting={meetingId}&join=1";
    public static string AnswerPath(Guid meetingId) => $"api/meeting-rooms/meetings/{meetingId}/ring/answer";

    /// The stored "meeting.invited" notification of this meeting.
    public static bool IsInviteOf(Guid meetingId, string? eventType, string? targetUrl, string? targetKey) =>
        eventType == "meeting.invited"
        && (string.Equals(targetKey, $"meeting:{meetingId}", StringComparison.OrdinalIgnoreCase)
            || targetUrl?.Contains($"meeting={meetingId}", StringComparison.OrdinalIgnoreCase) == true);

    /// "callStateChanged" (CallRoomDto): a call that rings me or that I am in. It goes before a meeting ring.
    public static bool IsMyCall(JsonElement room, Guid me)
    {
        if (room.ValueKind != JsonValueKind.Object) return false;
        var status = Text(room, "status");
        var ringing = Is(status, "ringing");
        if (!ringing && !Is(status, "active")) return false;
        if (!room.TryGetProperty("participants", out var list) || list.ValueKind != JsonValueKind.Array) return false;
        foreach (var p in list.EnumerateArray())
        {
            if (!Guid.TryParse(Text(p, "userId"), out var id) || id != me) continue;
            var mine = Text(p, "status");
            // "invited" in a running group call is one I did not take: not a call I am in.
            return Is(mine, "accepted") || (ringing && Is(mine, "invited"));
        }
        return false;

        static string? Text(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static bool Is(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}

/// "meetingRingEnded": joined | declined | replied (answered outside the ring) | cancelled | removed. A missed ring ends
/// by itself. Answering without an open ring sends an empty ringId.
public sealed record MeetingRingEnded(Guid RingId, Guid MeetingId, string? Reason)
{
    /// The person answered it themselves: the invitation is dealt with.
    public bool ByMe => Reason is "joined" or "declined" or "replied";
}

/// One ring card at a time, and what happens to the meeting's invitation notification meanwhile (either of the two may
/// arrive first). Held while the card shows; given back when the ring was missed; dropped when it was answered.
public sealed class RingGate<T> where T : class
{
    /// The invitation of an answered ring may arrive just after the answer.
    private static readonly TimeSpan Settled = TimeSpan.FromSeconds(15);
    private readonly List<T> held = [];
    private readonly HashSet<Guid> over = [];
    private readonly Dictionary<Guid, DateTime> answered = [];

    public MeetingRing? Current { get; private set; }

    /// May this ring get a card? Not a second one while one rings (its notification goes the normal way), and never
    /// one that already ended here.
    public bool Offer(MeetingRing ring)
    {
        if (Current is not null || over.Contains(ring.RingId)) return false;
        Current = ring;
        answered.Remove(ring.MeetingId);
        return true;
    }

    /// Is this the card on screen?
    public bool Ends(MeetingRingEnded e) =>
        Current is { } c && (e.RingId == Guid.Empty ? c.MeetingId == e.MeetingId : c.RingId == e.RingId);

    /// Joined or declined on another device, with or without a card here: its invitation, if still on its way, is not shown.
    public void Answered(Guid meetingId, DateTime now) => answered[meetingId] = now;

    /// The server ended this ring, maybe before its card was up: it never gets one.
    public void Over(Guid ringId) => over.Add(ringId);

    /// True = don't show this notification now.
    public bool Absorb(T item, string? eventType, string? targetUrl, string? targetKey, DateTime now)
    {
        if (Current is { } ring && MeetingRing.IsInviteOf(ring.MeetingId, eventType, targetUrl, targetKey)) { held.Add(item); return true; }
        return answered.Any(a => now - a.Value < Settled && MeetingRing.IsInviteOf(a.Key, eventType, targetUrl, targetKey));
    }

    /// Invitations that were already on screen when the ring came.
    public void Hold(IEnumerable<T> items) => held.AddRange(items);

    /// The card is gone. <paramref name="missed"/> (expired, a 1:1 call took over, gone while offline): returns the
    /// held notifications to show now. Otherwise they stay in the Inbox only.
    public List<T> End(bool missed, DateTime now)
    {
        if (Current is not { } ring) return [];
        Current = null;
        over.Add(ring.RingId);
        List<T> back = missed ? [.. held] : [];
        held.Clear();
        if (!missed) answered[ring.MeetingId] = now;
        return back;
    }

    public void Clear() { Current = null; held.Clear(); over.Clear(); answered.Clear(); }
}
