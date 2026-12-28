using System.Globalization;
using System.Text;
using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Calendar.External;

/// The read-only ICS feed of one person's own iPop calendar (#110, LAN only): their events and the meetings they
/// organise or did not decline, −30..+180 days. Private events and everything mirrored from another system
/// (iDesk, MDaemon, Google: Source != null) are never included. "Busy only" writes SUMMARY:Busy without place/notes.
public static class CalendarIcsWriter
{
    public const int PastDays = 30;
    public const int AheadDays = 180;

    public sealed record IcsItem(string Uid, string Title, DateTime StartAt, DateTime EndAt, bool AllDay, string? Location, string? Notes,
        string? MeetingCode = null);

    public static async Task<List<IcsItem>> LoadAsync(IPopDbContext db, Guid userId, DateTime nowUtc, CancellationToken ct)
    {
        var from = nowUtc.Date.AddDays(-PastDays);
        var to = nowUtc.Date.AddDays(AheadDays);
        var events = await db.CalendarEvents.AsNoTracking()
            .Where(e => e.OwnerId == userId && e.MeetingId == null && e.Source == null && e.Visibility != CalendarVisibility.Private
                && e.StartAt < to && e.EndAt > from)
            .Select(e => new IcsItem("event-" + e.Id, e.Title, e.StartAt, e.EndAt, e.AllDay, e.Location, e.Notes))
            .ToListAsync(ct);
        var meetings = await db.Meetings.AsNoTracking()
            .Where(m => m.Status != MeetingStatus.Cancelled && m.Visibility != CalendarVisibility.Private && m.StartAt < to && m.EndAt > from
                && (m.OrganizerId == userId || m.Attendees.Any(a => a.UserId == userId && a.RsvpStatus != "decline")))
            .Select(m => new
            {
                m.Id, m.Title, m.StartAt, m.EndAt, m.Location, m.MeetingCode,
                AllDay = db.CalendarEvents.Where(e => e.MeetingId == m.Id).Select(e => e.AllDay).FirstOrDefault(),
            })
            .ToListAsync(ct);
        events.AddRange(meetings.Select(m => new IcsItem("meeting-" + m.Id, m.Title, m.StartAt, m.EndAt, m.AllDay, m.Location, null, m.MeetingCode)));
        return events.OrderBy(e => e.StartAt).ToList();
    }

    /// <paramref name="webUrl"/>: the site a hall-room meeting's link points to. Owner rule (Meeting rooms 10): calendars outside
    /// iPop get the Meeting ID and the link without the passcode, and only with details on; the passcode is never read here.
    public static string Write(IEnumerable<IcsItem> items, bool includeDetails, string host, DateTime nowUtc, string? webUrl = null)
    {
        var sb = new StringBuilder();
        void Line(string s) => Fold(sb, s);
        Line("BEGIN:VCALENDAR");
        Line("VERSION:2.0");
        Line("PRODID:-//iPop//Calendar feed//EN");
        Line("CALSCALE:GREGORIAN");
        Line("METHOD:PUBLISH");
        Line("X-WR-CALNAME:iPop");
        var stamp = Utc(nowUtc);
        foreach (var e in items)
        {
            Line("BEGIN:VEVENT");
            Line($"UID:{e.Uid}@{host}");
            Line($"DTSTAMP:{stamp}");
            if (e.AllDay)
            {
                Line("DTSTART;VALUE=DATE:" + e.StartAt.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
                var end = e.EndAt.Date > e.StartAt.Date ? e.EndAt : e.StartAt.Date.AddDays(1);
                Line("DTEND;VALUE=DATE:" + end.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
            }
            else
            {
                Line("DTSTART:" + Utc(e.StartAt));
                Line("DTEND:" + Utc(e.EndAt));
            }
            Line("SUMMARY:" + Escape(includeDetails ? e.Title : "Busy"));
            if (includeDetails && !string.IsNullOrWhiteSpace(e.Location)) Line("LOCATION:" + Escape(e.Location));
            if (includeDetails && !string.IsNullOrWhiteSpace(e.Notes)) Line("DESCRIPTION:" + Escape(e.Notes));
            if (includeDetails && e.MeetingCode is { } code && Uri.TryCreate(webUrl, UriKind.Absolute, out _))
            {
                var link = MeetingInvitationText.LinkWithoutPasscode(code, webUrl);
                Line("URL:" + link);
                Line("DESCRIPTION:" + Escape($"Meeting ID: {MeetingCodes.Format(code)}\nJoin: {link}\n{MeetingInvitationText.NetworkNote}"));
            }
            Line("CLASS:" + (includeDetails ? "PUBLIC" : "PRIVATE"));
            Line("TRANSP:OPAQUE");
            Line("END:VEVENT");
        }
        Line("END:VCALENDAR");
        return sb.ToString();
    }

    private static string Utc(DateTime t) =>
        DateTime.SpecifyKind(t, DateTimeKind.Utc).ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    /// TEXT escaping (RFC 5545 §3.3.11); CR dropped, LF → \n.
    public static string Escape(string s) => s.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,")
        .Replace("\r\n", "\n").Replace("\r", "").Replace("\n", "\\n");

    /// Lines longer than 75 octets continue on the next line after a space (§3.1), never splitting a UTF-8 sequence.
    private static void Fold(StringBuilder sb, string line)
    {
        var bytes = 0;
        var first = true;
        foreach (var r in line.EnumerateRunes())
        {
            var n = r.Utf8SequenceLength;
            if (bytes + n > (first ? 75 : 74)) { sb.Append("\r\n "); bytes = 0; first = false; }
            sb.Append(r.ToString());
            bytes += n;
        }
        sb.Append("\r\n");
    }
}
