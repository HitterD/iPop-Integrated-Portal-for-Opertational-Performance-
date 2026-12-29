namespace IPop.Core.Entities;

/// Rapat/undangan meeting (Mail Outlook & Kalender). Dikirim sebagai surat internal
/// (SourceMailId) dan punya daftar peserta dengan RSVP.
public class Meeting
{
    public Guid Id { get; set; }
    public required string Title { get; set; }
    public DateTime StartAt { get; set; }
    public DateTime EndAt { get; set; }
    public string? TimeZone { get; set; }
    public string? Location { get; set; }
    public string? Link { get; set; }
    public string? Agenda { get; set; }
    public Guid OrganizerId { get; set; }
    /// <see cref="MeetingStatus"/>: aktif | cancelled
    public string Status { get; set; } = MeetingStatus.Active;
    /// Surat undangan yang membawa rapat ini.
    public Guid? SourceMailId { get; set; }
    /// Ruang obrolan asal (bila dibuat dari ruang).
    public Guid? RoomId { get; set; }
    /// Menit sebelum mulai untuk pengingat.
    public int? ReminderMinutes { get; set; }
    /// <see cref="CalendarVisibility"/> for people who aren't invited: public | busy | private.
    public string Visibility { get; set; } = CalendarVisibility.Busy;
    /// A delegate who sent this meeting on the organizer's behalf ("Sent by X on behalf of Y").
    public Guid? SentById { get; set; }
    /// 6-digit password for people who are not invited to a hall-room booking (Location "SJA Hall · …"); null for
    /// other meetings. Shown only to the organizer and non-declined attendees, never logged.
    public string? RoomPassword { get; set; }
    /// The passcode before the organizer last changed it: only to tell an old link apart ("This link no longer works").
    /// Never admits anyone.
    public string? RoomPasswordPrevious { get; set; }
    /// The 9-digit Meeting ID of a hall-room booking (Meeting rooms 10): new for every booking, unique, kept when the
    /// booking is moved in time or to another room, dropped when it leaves the hall rooms. Link: /calls/j/{MeetingCode}.
    public string? MeetingCode { get; set; }
    /// Lock room (organizer, only while the booking holds the room): nobody new may join, people inside stay.
    public DateTime? RoomLockedAt { get; set; }
    public Guid? RoomLockedById { get; set; }
    /// <see cref="MeetingKind"/>: voice | room | inperson; null = a plain event with no meeting semantics (v3 §1).
    /// For room meetings the room itself still comes from Location ("SJA Hall · {Name}").
    public string? Kind { get; set; }
    public DateTime CreatedAt { get; set; }

    public User Organizer { get; set; } = default!;
    public ICollection<MeetingAttendee> Attendees { get; set; } = [];
}

/// The one set of Meeting.Kind values (meeting scheduling v3 §1).
public static class MeetingKind
{
    /// Scheduled LiveKit group call, audio only. No room, no password.
    public const string Voice = "voice";
    /// One of the SJA Hall meeting rooms (Location "SJA Hall · {Name}"); v2 booking/password/lock rules.
    public const string Room = "room";
    /// A free-text place; no Join.
    public const string InPerson = "inperson";
    /// A plain event that has people (RSVP) but no call: the organizer picked the Event tile and invited people or a
    /// chat group. Never inferred (<see cref="Infer"/> is the backfill rule and stays as is): only an explicit "event" is stored.
    public const string Event = "event";
    /// The Location every voice meeting carries.
    public const string OnlineLocation = "Online · iPop Meeting";

    public static bool IsValid(string? kind) => kind is Voice or Room or InPerson or Event;

    /// The kind to report: the stored one when valid, else <see cref="Infer"/> (rows an older binary wrote during a rollout).
    public static string? Of(string? stored, string? location, bool hasAttendees) =>
        IsValid(stored) ? stored : Infer(location, hasAttendees);

    /// The single rule used by the backfill migration, by creates that send no kind, and by the client fallback:
    /// an "SJA Hall" location is a room, the online location (or no place but people) is voice, any other text is
    /// in person, and no place and no people is a plain event (null).
    public static string? Infer(string? location, bool hasAttendees)
    {
        var l = location?.Trim();
        if (string.IsNullOrEmpty(l)) return hasAttendees ? Voice : null;
        if (l.StartsWith("SJA Hall", StringComparison.OrdinalIgnoreCase)) return Room;
        if (l == OnlineLocation) return Voice;
        return InPerson;
    }
}

/// The one set of Meeting.Status values. "dibatalkan" was an older spelling of Cancelled;
/// migration UnifyMeetingCancelledStatus rewrote those rows, nothing writes it any more.
public static class MeetingStatus
{
    public const string Active = "aktif";
    public const string Cancelled = "cancelled";
}

/// Peserta rapat beserta jawaban RSVP-nya.
public class MeetingAttendee
{
    public Guid Id { get; set; }
    public Guid MeetingId { get; set; }
    public Guid UserId { get; set; }
    /// Wajib hadir (true) atau opsional (false).
    public bool Required { get; set; } = true;
    /// pending | accept | maybe | decline
    public string RsvpStatus { get; set; } = "pending";
    public string? Note { get; set; }
    public DateTime? RespondedAt { get; set; }
    /// A full delegate who answered on this attendee's behalf.
    public Guid? RespondedById { get; set; }
    /// How they got in: true = only as a member of the chat group (Meeting.RoomId), false = invited directly or the organizer,
    /// null = written before 2026-12-29, unknown. See GroupEventAccess.
    public bool? FromGroup { get; set; }

    public Meeting Meeting { get; set; } = default!;
    public User User { get; set; } = default!;
}

/// Event kalender (bisa dari rapat atau berdiri sendiri, bisa terkait ruang obrolan).
public class CalendarEvent
{
    public Guid Id { get; set; }
    public required string Title { get; set; }
    public DateTime StartAt { get; set; }
    public DateTime EndAt { get; set; }
    /// rapat | kerja
    public string Type { get; set; } = "kerja";
    public Guid OwnerId { get; set; }
    public Guid? RoomId { get; set; }
    public Guid? MeetingId { get; set; }
    /// Sepanjang hari: StartAt/EndAt menandai tanggal, jam diabaikan di tampilan.
    public bool AllDay { get; set; }
    /// "Show as Free" (iCalendar TRANSP:TRANSPARENT / Google transparency "transparent", e.g. Google's holiday
    /// calendars): shown on the owner's calendar but never a Busy block in Find a time, Free now, shared overlays or
    /// conflict checks. False (Busy) for everything made in iPop and for rows older than this column.
    public bool IsFree { get; set; }
    public string? Location { get; set; }
    public string? Link { get; set; }
    public string? Notes { get; set; }
    /// Menit sebelum mulai untuk pengingat; null = tanpa pengingat.
    public int? ReminderMinutes { get; set; }
    /// Kapan pengingat event pribadi terkirim (event rapat memakai MeetingReminder).
    public DateTime? ReminderSentAt { get; set; }
    /// <see cref="CalendarVisibility"/> for other people: public | busy | private (meeting rows follow the Meeting).
    public string Visibility { get; set; } = CalendarVisibility.Busy;
    /// A delegate who created this event on the owner's behalf; null = the owner.
    public Guid? CreatedById { get; set; }
    /// The delegate who last changed it on the owner's behalf; null = the owner.
    public Guid? UpdatedById { get; set; }
    /// Repeating events: every occurrence is its own row (own meeting, RSVP and reminders) sharing one
    /// SeriesId; <see cref="Recurrence"/> keeps the rule (e.g. "W:1,4;U:2026-12-31") for the form.
    public Guid? SeriesId { get; set; }
    public string? Recurrence { get; set; }
    /// Set for entries mirrored from another system (<see cref="CalendarSources"/>); those are read-only
    /// in iPop and keyed per owner by <see cref="ExternalId"/>. Null = made in iPop.
    public string? Source { get; set; }
    public string? ExternalId { get; set; }
    /// Where the entry is managed (opens the other system).
    public string? ExternalUrl { get; set; }
    /// Attendee names of a mirrored entry (JSON array of { name, userId? }); names only, never NIKs.
    public string? ExternalPeople { get; set; }
    /// The connected account (MDaemon / Google, #110) this mirror came from; its rows go when the account goes.
    public Guid? ExternalAccountId { get; set; }
    /// The account's calendar the mirror came from, e.g. "Calendar", "Tasks", "Personal".
    public string? ExternalCalendarName { get; set; }
    /// Admin → Event types (#206): Cuti, Sakit, Dinas luar, WFH or a custom type; null = a plain event. Set null when the
    /// type is removed.
    public Guid? CustomTypeId { get; set; }
    public DateTime CreatedAt { get; set; }

    public User Owner { get; set; } = default!;
    public Meeting? Meeting { get; set; }
    public CalendarEventType? CustomType { get; set; }
}

/// Systems whose bookings iPop mirrors onto calendars.
public static class CalendarSources
{
    /// A Zoom meeting booked in iDesk; ExternalId = bookingId.
    public const string IdeskZoom = "idesk-zoom";
    /// An ICT installation visit of an iDesk ticket; ExternalId = iDesk ticketId.
    public const string IdeskVisit = "idesk-visit";
    /// An event imported from MDaemon over CalDAV (#110); ExternalId = calendar key + UID + recurrence start.
    public const string Mdaemon = "mdaemon";
    /// An event imported from Google Calendar (#110); ExternalId = calendar key + event id.
    public const string Google = "google";

    /// Imported from a connected calendar account (MDaemon/Google), as opposed to iDesk.
    public static bool IsConnected(string? source) => source is Mdaemon or Google;

    public static bool IsExternal(string? source) => !string.IsNullOrEmpty(source);
}

/// A national or company holiday, set by admins: shown on everyone's calendar and avoided by Find a time.
public class CompanyHoliday
{
    public Guid Id { get; set; }
    public DateTime Date { get; set; }
    public required string Title { get; set; }
    /// "national" | "cuti" (cuti bersama, collective leave) | "company" (an SJA day off).
    public string Kind { get; set; } = "national";
    /// "manual" (typed by an admin) | "google" (Google public "Hari libur di Indonesia", synced daily).
    public string Source { get; set; } = "manual";
    /// The VEVENT UID of a Google row; null for manual rows.
    public string? ExternalUid { get; set; }
    /// Hidden by an admin: kept (so the daily sync does not bring it back) but shown to nobody and ignored by Find a time.
    public bool IsHidden { get; set; }
    /// Only for people of this site (plant); null = everyone.
    public Guid? SiteId { get; set; }
    public Guid? CreatedById { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// Pengingat terjadwal untuk rapat/event — diproses worker, dikirim via notifikasi.
public class MeetingReminder
{
    public Guid Id { get; set; }
    public Guid MeetingId { get; set; }
    public Guid UserId { get; set; }
    public DateTime SendAt { get; set; }
    public DateTime? SentAt { get; set; }

    public Meeting Meeting { get; set; } = default!;
    public User User { get; set; } = default!;
}
