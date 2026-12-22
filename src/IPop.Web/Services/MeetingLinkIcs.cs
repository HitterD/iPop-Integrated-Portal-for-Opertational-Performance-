using System.Text;
using IPop.Application.Hall;
using IPop.Application.MeetingRooms;

namespace IPop.Web.Services;

/// "Add to Calendar" on the prep screen: a one-event .ics made in the page. The link in it is the meeting's page without
/// the passcode (owner rule: calendars outside iPop get the link only); the Meeting ID is in the description.
public static class MeetingLinkIcs
{
    public static string Build(MeetingLinkDto l, string baseUri)
    {
        var url = new Uri(new Uri(baseUri), MeetingCodes.LinkPath(l.MeetingCode).TrimStart('/')).ToString();
        var sb = new StringBuilder();
        void Line(string s) => sb.Append(s).Append("\r\n");
        Line("BEGIN:VCALENDAR");
        Line("VERSION:2.0");
        Line("PRODID:-//iPop//Meeting rooms//EN");
        Line("METHOD:PUBLISH");
        Line("BEGIN:VEVENT");
        Line($"UID:{l.MeetingId:N}@ipop");
        Line($"DTSTAMP:{Stamp(DateTime.UtcNow)}");
        Line($"DTSTART:{Stamp(l.StartAt)}");
        Line($"DTEND:{Stamp(l.EndAt)}");
        Line($"SUMMARY:{Text(l.Title)}");
        Line($"LOCATION:{Text(HallBooking.Location(l.RoomName))}");
        Line($"URL:{url}");
        Line($"DESCRIPTION:{Text($"iPop meeting room {l.RoomName}. Meeting ID: {MeetingCodes.Format(l.MeetingCode)}. Join: {url}. Requires office network or VPN.")}");
        Line("END:VEVENT");
        Line("END:VCALENDAR");
        return sb.ToString();
    }

    private static string Stamp(DateTime t) =>
        (t.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : t.ToUniversalTime()).ToString("yyyyMMdd'T'HHmmss'Z'");

    /// RFC 5545 TEXT escaping; line folding is left to the reader (all lines here are short enough for common clients).
    private static string Text(string s) =>
        s.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\r\n", "\\n").Replace("\n", "\\n").Replace("\r", "");
}
