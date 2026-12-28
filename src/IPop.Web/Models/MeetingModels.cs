namespace IPop.Web.Models;

/// Client mirror of the API's MeetingAttendeeDto. People are keyed by UserId; Nik is admin-only (or my own) and never rendered.
public record MeetingAttendeeInfo(Guid UserId, string Name, string? Nik, bool Required, string RsvpStatus, string? Note);

/// Client mirror of the API's MeetingDto (GET /api/meetings/upcoming, /api/meetings/{id}). The organizer is keyed by
/// OrganizerId; OrganizerNik is admin-only (or my own).
public record MeetingInfo(Guid Id, string Title, DateTime StartAt, DateTime EndAt, string? TimeZone,
    string? Location, string? Link, Guid OrganizerId, string OrganizerName, string? OrganizerNik,
    string Status, IReadOnlyList<MeetingAttendeeInfo> Attendees, int AcceptCount, int MaybeCount,
    int DeclineCount, int PendingCount, string MyResponse, string? Agenda = null, string? RoomName = null,
    Guid? RoomId = null, int? ReminderMinutes = null, string? RoomPassword = null, string? Kind = null, string? RoomKey = null);

/// A recording of a past meeting the viewer may watch (GET /api/meetings/past).
public record RecordingChipInfo(Guid Id, DateTime StartedAt, int? DurationSeconds);

/// One past meeting: the meeting, how many were there (see MeetingEndpoints.LoadPastAsync) and its watchable recordings.
public record PastMeetingInfo(MeetingInfo Meeting, int? Attended, IReadOnlyList<RecordingChipInfo> Recordings);

/// A page of past meetings, newest first; the next page asks with before = the last StartAt.
public record PastMeetingsPageInfo(IReadOnlyList<PastMeetingInfo> Items, int Total, bool HasMore);

/// A person for avatar stacks: UserId for the photo/colour (step C); Key (opaque NIK) only when there is no id. Never printed.
public record MeetingPersonRef(string Key, string Name, Guid? UserId = null);
