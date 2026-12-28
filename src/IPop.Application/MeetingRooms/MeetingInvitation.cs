using System.Globalization;
using System.Net;
using IPop.Application.Hall;

namespace IPop.Application.MeetingRooms;

/// What an invitation needs (Meeting rooms 10, PR B): GET /api/meeting-rooms/meetings/{id}/invitation, for the organizer and
/// invitees who did not decline. Times are UTC; <paramref name="UtcOffsetMinutes"/> is the offset of the booker's time zone
/// at the start, so every copy of the invitation shows the booker's clock. People by user id and name, never a NIK.
public record MeetingInvitationDto(Guid MeetingId, string MeetingCode, string Passcode, string Title, string RoomKey, string RoomName,
    DateTime StartAt, DateTime EndAt, Guid OrganizerId, string OrganizerName, int UtcOffsetMinutes);

/// The one invitation text of iPop: Copy invitation, iPop Chat, Email and WhatsApp all come from here.
/// The passcode is in the text and in the link's fragment (#p=…): never in a path or a query.
public static class MeetingInvitationText
{
    public const string NetworkNote = "Requires office network or VPN.";
    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    /// https://host/calls/j/482193706#p=483920
    public static string Link(MeetingInvitationDto m, string baseUri) => LinkWithoutPasscode(m.MeetingCode, baseUri) + "#p=" + m.Passcode;

    /// The link for calendars outside iPop: it opens the meeting, which then asks for the passcode.
    public static string LinkWithoutPasscode(string meetingCode, string baseUri) =>
        new Uri(new Uri(baseUri), MeetingCodes.LinkPath(meetingCode)).ToString();

    /// WIB / WITA / WIT, else "UTC+5:30".
    public static string ZoneLabel(int offsetMinutes) => offsetMinutes switch
    {
        420 => "WIB",
        480 => "WITA",
        540 => "WIT",
        0 => "UTC",
        _ => $"UTC{(offsetMinutes < 0 ? "-" : "+")}{Math.Abs(offsetMinutes) / 60}{(offsetMinutes % 60 == 0 ? "" : $":{Math.Abs(offsetMinutes) % 60:00}")}",
    };

    /// "Tue 22 Dec 2026, 10:00–11:00"; an end on another day carries its date.
    public static string When(MeetingInvitationDto m)
    {
        var (s, e) = (Local(m.StartAt, m), Local(m.EndAt, m));
        return $"{s.ToString("ddd d MMM yyyy, HH:mm", En)}–{e.ToString(e.Date == s.Date ? "HH:mm" : "ddd d MMM yyyy, HH:mm", En)}";
    }

    public static string Subject(MeetingInvitationDto m) => $"Invitation: {Title(m)}, {Local(m.StartAt, m).ToString("ddd d MMM HH:mm", En)}";

    /// Copy invitation, iPop Chat and (as HTML) Email.
    public static string Full(MeetingInvitationDto m, string baseUri) => string.Join("\n",
        $"{m.OrganizerName} invited you to a meeting on iPop.",
        "",
        $"Topic: {Title(m)}",
        $"Time: {When(m)} ({ZoneLabel(m.UtcOffsetMinutes)})",
        $"Room: {m.RoomName}",
        "",
        "Join from this link:",
        Link(m, baseUri),
        "",
        "Or in iPop: Calls & Meetings > Join a meeting",
        $"Meeting ID: {MeetingCodes.Format(m.MeetingCode)}",
        $"Passcode: {RoomPasswords.Format(m.Passcode)}",
        "",
        "You can join from 10 minutes before the start.",
        NetworkNote + " An iPop account is needed.");

    /// The same facts in WhatsApp's form (*bold*).
    public static string WhatsApp(MeetingInvitationDto m, string baseUri) => string.Join("\n",
        "*Meeting invitation · iPop*",
        $"*{Title(m).Replace("*", "")}*",
        $"{When(m)} {ZoneLabel(m.UtcOffsetMinutes)}",
        $"Room: {m.RoomName}",
        "",
        $"Join: {Link(m, baseUri)}",
        $"Meeting ID: {MeetingCodes.Format(m.MeetingCode)}",
        $"Passcode: {RoomPasswords.Format(m.Passcode)}",
        "",
        NetworkNote + " An iPop account is needed.");

    /// Opens the WhatsApp app itself. Never https://wa.me/?text=…: that would send the passcode to a web server in a query.
    public static string WhatsAppUri(MeetingInvitationDto m, string baseUri) => "whatsapp://send?text=" + Uri.EscapeDataString(WhatsApp(m, baseUri));

    /// <see cref="Full"/> as a mail body: every line encoded (title and names are typed by people), the link clickable.
    public static string Html(MeetingInvitationDto m, string baseUri)
    {
        var link = WebUtility.HtmlEncode(Link(m, baseUri));
        return string.Concat(Full(m, baseUri).Split('\n').Select(l =>
        {
            var line = WebUtility.HtmlEncode(l);
            return line.Length == 0 ? "<p><br></p>" : line == link ? $"<p><a href=\"{link}\">{link}</a></p>" : $"<p>{line}</p>";
        }));
    }

    /// One line, whatever was typed.
    private static string Title(MeetingInvitationDto m) => string.Join(' ', m.Title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static DateTime Local(DateTime utc, MeetingInvitationDto m) =>
        (utc.Kind == DateTimeKind.Local ? utc.ToUniversalTime() : utc).AddMinutes(m.UtcOffsetMinutes);
}
