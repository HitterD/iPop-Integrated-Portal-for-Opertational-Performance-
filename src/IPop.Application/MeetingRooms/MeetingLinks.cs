namespace IPop.Application.MeetingRooms;

/// Where a meeting link stands for the person who opened it (Meeting rooms 10, prep screen).
public static class MeetingLinkState
{
    /// Inside the booking's window (from 10 minutes before the start): Join.
    public const string Ready = "ready";
    /// More than 10 minutes before the start: countdown + Add to Calendar.
    public const string Early = "early";
    /// The booking no longer holds the room: "This meeting has ended".
    public const string Ended = "ended";
    public const string Cancelled = "cancelled";
    /// The organizer locked the room and the viewer is neither invited nor inside.
    public const string Locked = "locked";
    /// The passcode was right before the organizer changed it: "This link no longer works".
    public const string OldPasscode = "old_passcode";
}

/// One booking as its link shows it. Only sent after a right Meeting ID + passcode. For the previous passcode
/// (<see cref="MeetingLinkState.OldPasscode"/>) only the state, the Meeting ID and the organizer are filled in. Times are UTC. People are by user id and name: never a NIK.
/// <paramref name="InvitedCount"/>: non-declined attendees. <paramref name="LockedByName"/>/<paramref name="LockedAt"/> only
/// while locked.
public record MeetingLinkDto(Guid MeetingId, string MeetingCode, string RoomKey, string RoomName, string Title, DateTime StartAt,
    DateTime EndAt, Guid OrganizerId, string OrganizerName, string State, DateTime OpensAt, IReadOnlyList<MeetingRoomPerson> People,
    int InvitedCount, int Capacity, bool IsOrganizer, DateTime? LockedAt = null, string? LockedByName = null);

/// <paramref name="Error"/>: null (Link set), "wrong" (the Meeting ID or the passcode: one answer for both, TriesLeft),
/// "too_many_attempts" (RetryAfterSeconds), "not_invited" (right passcode, but taken off the meeting).
public record MeetingLinkResult(MeetingLinkDto? Link, string? Error, int TriesLeft = 0, int RetryAfterSeconds = 0);

/// <paramref name="Error"/> of a meeting opened by its id: "not_found", "not_invited" (taken off), "password_required" (not invited).
public record MeetingOpenResult(MeetingLinkDto? Link, string? Error);

public interface IMeetingLinkService
{
    /// The same page for someone who is invited: no Meeting ID and no passcode (/calls?tab=scheduled&meeting={id}&join=1).
    Task<MeetingOpenResult> OpenMeetingAsync(Guid userId, Guid meetingId, CancellationToken ct);
    /// Joins THIS meeting, never whatever booking holds its room. Join is null when it is not open (Check.Link.State says why).
    Task<(MeetingOpenResult Check, MeetingRoomJoinResult? Join)> JoinMeetingAsync(Guid userId, Guid meetingId, CancellationToken ct);
    /// The person's own meeting in a room that runs now or starts within an hour: old links name the room only.
    Task<Guid?> MineInRoomAsync(Guid userId, string roomKey, CancellationToken ct);
    /// Checks the Meeting ID + passcode (every check, right or wrong, link or typed, goes through the one per-user
    /// limiter; a right one costs nothing) and describes the booking.
    Task<MeetingLinkResult> OpenAsync(Guid userId, string? code, string? passcode, CancellationToken ct);
    /// The same check, then joins when the state is <see cref="MeetingLinkState.Ready"/>. Otherwise Join is null and the
    /// state says why (Check.Link.State). Join errors are the room's (room_full, room_locked, media_unavailable, …).
    Task<(MeetingLinkResult Check, MeetingRoomJoinResult? Join)> JoinAsync(Guid userId, string? code, string? passcode, CancellationToken ct);
    /// The invitation of a hall-room booking for the organizer or an invitee who did not decline; null for anyone else, a
    /// cancelled meeting and one without a Meeting ID. The times carry the booker's zone.
    Task<MeetingInvitationDto?> InvitationAsync(Guid userId, Guid meetingId, CancellationToken ct);
    /// Organizer only. Locking needs the booking to hold the room now; unlocking always works.
    /// Errors: "not_found", "forbidden", "cancelled", "not_hall_room", "not_running".
    Task<string?> SetLockAsync(Guid userId, Guid meetingId, bool locked, CancellationToken ct);
    /// After a passcode change: removes the admitted guests of that booking who are not in the room now, so the old
    /// passcode cannot bring them back from the Rooms tab. People inside stay. Nothing is removed when LiveKit cannot say
    /// who is inside (removing them would let the booking worker drop people who are inside). Returns the rows removed.
    Task<int> ForgetGuestsOutsideAsync(Guid meetingId, CancellationToken ct);
}
