using IPop.Application.Hall;
using IPop.Web.Models;
using IPop.Web.Pages;

namespace IPop.Web.Components.Meetings;

/// One person on the detail's People list. Key is opaque (photo/colour lookup only).
/// UserId: the avatar key (item 230 step C); Key (a NIK) stays only as the fallback for rows without an id.
public record MeetingDetailPerson(string Key, string Name, string Rsvp, bool IsMe, bool IsOrganizer, bool Required = true, Guid? UserId = null);

/// What <see cref="MeetingDetail"/> shows, built from a Calls MeetingDto (<see cref="FromMeeting"/>) or a Calendar
/// event detail (<see cref="FromEvent"/>), so both screens render the same panel (meeting scheduling v3 §5/§6).
public sealed record MeetingDetailModel
{
    public required Guid MeetingId { get; init; }
    public Guid? EventId { get; init; }
    public required string Title { get; init; }
    /// UTC.
    public required DateTime StartAt { get; init; }
    public required DateTime EndAt { get; init; }
    /// voice | room | inperson | event (a plain event with people: RSVP, no call) | null.
    public string? Kind { get; init; }
    public string? RoomKey { get; init; }
    public string? Location { get; init; }
    /// The external meeting link the organizer typed (Zoom, Teams…), as typed; use <see cref="ExternalLink"/> to open it.
    public string? Link { get; init; }
    /// The chat group the meeting is posted in (Calendar only), else null.
    public string? ChatGroupName { get; init; }
    /// Normal | Private (the Calendar event's "who can see it"); null = not known here (Calls list), no row.
    public string? Visibility { get; init; }
    public bool Cancelled { get; init; }
    public string? OrganizerKey { get; init; }
    /// The organizer's user id: avatar and "Message host" link by id; OrganizerKey only when it is unknown.
    public Guid? OrganizerId { get; init; }
    public required string OrganizerName { get; init; }
    public bool OrganizerIsMe { get; init; }
    /// Organizer, or a delegate who may edit (Calendar CanEdit): Edit, Cancel and Change room.
    public bool CanManage { get; init; }
    public string? Agenda { get; init; }
    public int? ReminderMinutes { get; init; }
    public string? RepeatText { get; init; }
    /// LiveKit room name of a voice meeting ("meeting-{id:N}"), for /meet/{name}.
    public string? JoinRoomName { get; init; }
    /// My answer (accept | maybe | decline | pending), null when I'm not invited.
    public string? MyResponse { get; init; }
    public IReadOnlyList<MeetingDetailPerson> People { get; init; } = [];
    /// Past meetings: how many were there (null = unknown) and the recordings I may watch.
    public int? Attended { get; init; }
    public IReadOnlyList<RecordingChipInfo> Recordings { get; init; } = [];

    public string? RoomName => MeetingKinds.RoomName(RoomKey);

    /// The typed link as an absolute http(s) address that is safe to open ("zoom.us/j/1" gets https://), else null.
    public string? ExternalLink => ExternalUrl(Link);

    public static string? ExternalUrl(string? link)
    {
        var l = link?.Trim();
        if (string.IsNullOrEmpty(l)) return null;
        if (!l.Contains("://")) l = "https://" + l;
        return Uri.TryCreate(l, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && !string.IsNullOrEmpty(u.Host) ? u.ToString() : null;
    }

    /// A meeting with no call: In person and Event (the answer sits in the header; there is no Join).
    public bool NoCall => Kind is MeetingKinds.InPerson or MeetingKinds.Event;

    /// Someone who may only answer: the organizer (or a delegate) manages, everyone else is told who to ask.
    public bool ShowsRoleNote => !CanManage && !OrganizerIsMe && !Cancelled;

    /// "Yudi" from "YUDI ARTA TRIRENSILA": the first name, capitalised, for "Let Yudi know".
    public string OrganizerFirstName => FirstName(OrganizerName);

    public static string FirstName(string name)
    {
        var f = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? name;
        return f.Length == 0 ? f : char.ToUpperInvariant(f[0]) + f[1..].ToLowerInvariant();
    }

    /// "Join opens at 08:50": the Join window opens <see cref="CallsSchedule.JoinLead"/> before the start, in local time.
    public string JoinOpensText => $"Join opens at {(StartAt.ToLocalTime() - CallsSchedule.JoinLead):HH\\:mm}";

    /// The Reminder row is shown only while the reminder is still ahead: once it is due it has fired, and a meeting made
    /// less than its reminder lead before the start never got one. Not for someone who answered Can't go (no reminder).
    public bool ShowsReminder(DateTime nowUtc) =>
        ReminderMinutes is > 0 && MyResponse != "decline" && nowUtc < StartAt.AddMinutes(-ReminderMinutes.Value);

    /// The password box (CalendarRoomPassword) is asked for only on a room meeting that is not cancelled, and only by
    /// its organizer or a non-declined invitee — the API returns the password to nobody else.
    public bool ShowsPassword => Kind == MeetingKinds.Room && RoomName is not null && !Cancelled
        && (OrganizerIsMe || MyResponse is { } r && r != "decline");

    /// Where Join goes: room → the Meeting Rooms tab join (same as CalendarRoomJoin), voice → /meet/{room}.
    public string? JoinHref => Kind switch
    {
        MeetingKinds.Room when RoomKey is not null && RoomName is not null => $"/calls?tab=rooms&join={RoomKey}",
        MeetingKinds.Voice when JoinRoomName is not null => $"/meet/{JoinRoomName}",
        _ => null,
    };

    public static MeetingDetailModel FromMeeting(MeetingInfo m, Guid? me)
    {
        var kind = CallsSchedule.KindOf(m.Kind, m.Location, m.Attendees.Count > 0);
        var mine = m.Attendees.FirstOrDefault(a => a.UserId == me);
        var organizerIsMe = me is not null && m.OrganizerId == me;
        return new MeetingDetailModel
        {
            MeetingId = m.Id,
            Title = m.Title,
            StartAt = m.StartAt,
            EndAt = m.EndAt,
            Kind = kind,
            RoomKey = kind == MeetingKinds.Room ? m.RoomKey ?? HallBooking.RoomKey(m.Location) : null,
            Location = m.Location,
            Link = m.Link,
            Cancelled = m.Status == "cancelled",
            OrganizerKey = m.OrganizerNik ?? m.OrganizerId.ToString("D"),
            OrganizerId = m.OrganizerId,
            OrganizerName = m.OrganizerName,
            OrganizerIsMe = organizerIsMe,
            CanManage = organizerIsMe,
            Agenda = m.Agenda,
            ReminderMinutes = m.ReminderMinutes,
            JoinRoomName = m.RoomName,
            MyResponse = organizerIsMe ? "accept" : mine?.RsvpStatus,
            People = Order(m.Attendees.Select(a => new MeetingDetailPerson(a.Nik ?? a.UserId.ToString("D"), a.Name, a.RsvpStatus, a.UserId == me,
                a.UserId == m.OrganizerId, a.Required, a.UserId))),
        };
    }

    /// From the Calendar event drawer (meeting items only: MeetingId must be set). OwnerName/OwnerId = the organizer
    /// (a meeting's event row belongs to its organizer); CanEdit covers edit delegates.
    public static MeetingDetailModel FromEvent(IPop.Web.Pages.Calendar.EventDetail e, Guid? me)
    {
        var kind = CallsSchedule.KindOf(e.MeetingKind, e.Location, e.Attendees.Count > 0);
        // OwnerNik is admin-only since item 240; the organizer is named by OwnerId.
        var ownerId = e.OwnerId ?? e.Attendees.FirstOrDefault(a => a.Nik is not null && a.Nik == e.OwnerNik)?.UserId;
        var organizerIsMe = me is not null && ownerId == me;
        var mine = e.Attendees.FirstOrDefault(a => a.UserId == me);
        var meetingId = e.MeetingId ?? Guid.Empty;
        return new MeetingDetailModel
        {
            MeetingId = meetingId,
            EventId = e.Id,
            Title = e.Title,
            StartAt = e.StartAt,
            EndAt = e.EndAt,
            Kind = kind,
            RoomKey = kind == MeetingKinds.Room ? e.RoomKey ?? HallBooking.RoomKey(e.Location) : null,
            Location = e.Location,
            Link = e.Link,
            ChatGroupName = e.RoomName,
            Visibility = e.Visibility == "private" ? "Private" : "Normal",
            Cancelled = e.MeetingStatus == "cancelled",
            OrganizerKey = e.OwnerNik ?? ownerId?.ToString("D"),
            OrganizerId = ownerId,
            OrganizerName = e.OwnerName,
            OrganizerIsMe = organizerIsMe,
            CanManage = organizerIsMe || e.CanEdit,
            Agenda = e.Notes,
            ReminderMinutes = e.ReminderMinutes,
            RepeatText = e.RecurrenceText,
            JoinRoomName = e.MeetingId is { } id ? $"meeting-{id:N}" : null,
            MyResponse = organizerIsMe ? "accept" : mine?.Rsvp,
            People = Order(e.Attendees.Select(a => new MeetingDetailPerson(a.Nik ?? a.UserId.ToString("D"), a.Name, a.Rsvp, a.UserId == me, a.UserId == ownerId, UserId: a.UserId))),
        };
    }

    /// Organizer first, then by name.
    private static List<MeetingDetailPerson> Order(IEnumerable<MeetingDetailPerson> people) =>
        people.OrderByDescending(p => p.IsOrganizer).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();

    /// Going = accept + maybe (and the organizer); Declined = decline; the rest have not answered.
    public static string Group(MeetingDetailPerson p) =>
        p.IsOrganizer || p.Rsvp is "accept" or "maybe" ? "going" : p.Rsvp == "decline" ? "declined" : "none";
}
