namespace IPop.Web.Services;

/// Builds the address that opens the one Calendar meeting form prefilled from another module (Chat, Mail,
/// Projects, Tickets, Notes, people cards). People go as per-tab tokens (<see cref="PeopleLinks"/>), never NIKs.
public sealed class CalendarLinks(PeopleLinks people)
{
    /// <param name="from">Shown on the form: "From chat ICT Team", "From mail “Budget review”".</param>
    public string NewMeeting(string? title = null, IEnumerable<string>? niks = null, Guid? roomId = null, DateTime? start = null,
        int? minutes = null, bool isPrivate = false, string? notes = null, string? from = null, string? location = null, string? kind = null,
        IEnumerable<Guid>? userIds = null)
    {
        var q = new List<string> { "new=1" };
        if (!string.IsNullOrWhiteSpace(title)) q.Add("title=" + Uri.EscapeDataString(Trim(title, 200)));
        var list = niks?.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().Take(100).ToList();
        // People known by user id (Mail: a normal user sees no NIK there) travel as tokens too; Calendar takes either.
        var all = new[] { people.Tokens(list ?? []), people.Tokens((userIds ?? []).Distinct().Take(100)) }.Where(t => t.Length > 0);
        if (all.Any()) q.Add("people=" + string.Join(",", all));
        if (roomId is { } r) q.Add("room=" + r);
        if (start is { } s) q.Add("start=" + Uri.EscapeDataString(s.ToUniversalTime().ToString("o")));
        if (minutes is > 0) q.Add("mins=" + minutes);
        if (isPrivate) q.Add("private=1");
        if (!string.IsNullOrWhiteSpace(notes)) q.Add("notes=" + Uri.EscapeDataString(Trim(notes, 1500)));
        if (!string.IsNullOrWhiteSpace(from)) q.Add("from=" + Uri.EscapeDataString(Trim(from, 80)));
        if (!string.IsNullOrWhiteSpace(location)) q.Add("location=" + Uri.EscapeDataString(Trim(location, 300)));
        if (kind is "voice" or "room" or "inperson") q.Add("kind=" + kind);
        return "/calendar?" + string.Join('&', q);
    }

    /// The event itself on the calendar (reminders, chat cards, Calls list, Dashboard).
    /// <paramref name="edit"/>: open the event's form instead of its detail (Calendar honours it only when the viewer may edit).
    public static string Event(Guid eventId, DateTime? startUtc = null, bool edit = false) =>
        $"/calendar?event={eventId}" + (startUtc is { } s ? $"&date={s.ToLocalTime():yyyy-MM-dd}" : "") + (edit ? "&edit=1" : "");

    private static string Trim(string s, int max) { s = s.Trim(); return s.Length > max ? s[..max] : s; }
}
