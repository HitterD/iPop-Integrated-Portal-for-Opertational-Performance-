namespace IPop.Application.MeetingRooms;

/// What happened to one person of POST /api/meeting-rooms/meetings/{id}/invite.
public static class MeetingInviteOutcome
{
    /// On the meeting now (also someone who had declined: they are asked again).
    public const string Invited = "invited";
    public const string AlreadyInvited = "already_invited";
    public const string AlreadyIn = "already_in";
    /// The organizer took them off this meeting: only the organizer can bring them back.
    public const string Removed = "removed";
    public const string NotFound = "not_found";
}

public record MeetingInviteResultDto(Guid UserId, string Result, bool Rang);
public record MeetingInviteResponse(IReadOnlyList<MeetingInviteResultDto> Results);

/// SignalR "meetingRing" on /hubs/calls: come in now. Never a NIK or a passcode. <paramref name="SecondsLeft"/> is what a
/// client counts down from: its own clock may be wrong.
public record MeetingRingDto(Guid RingId, Guid MeetingId, string Title, string RoomKey, string RoomName, Guid FromUserId, string FromName,
    DateTime StartedAt, DateTime ExpiresAt, int People, double SecondsLeft);

/// "meetingRingEnded": answered on some device of this person (joined | declined), or the meeting
/// was cancelled or they were taken off it. A missed ring ends by itself. Joined without an open ring: RingId is empty.
public record MeetingRingEndedDto(Guid RingId, Guid MeetingId, string Reason);

/// "meetingRingAnswered" to the one who invited: "Reinge can't join".
public record MeetingRingAnsweredDto(Guid MeetingId, Guid UserId, string Name, string Answer);

/// "meetingRingSounding": the Notifier on one of this person's PCs is sounding the ring now, or just stopped
/// (<paramref name="Reason"/>). DeviceId is the row of that PC, never its key.
public record MeetingRingSoundingDto(Guid RingId, Guid DeviceId, bool Sounding, string? Reason);

public static class MeetingRingEvents
{
    public const string Ring = "meetingRing", Ended = "meetingRingEnded", Answered = "meetingRingAnswered";
    public const string Joined = "joined", Declined = "declined", Cancelled = "cancelled", Removed = "removed";
    /// Said yes or maybe without going in (Notifications, Calendar, mail…).
    public const string Replied = "replied";
    public const string Sounding = "meetingRingSounding";
    /// Why the Notifier stopped sounding: closed with X, the sound could not play, or the card is over.
    public const string SoundDismissed = "dismissed", SoundFailed = "failed", SoundEnded = "ended";
    public static readonly TimeSpan Lasts = TimeSpan.FromSeconds(30);
}
