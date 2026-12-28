using System.Globalization;
using System.Text;

namespace IPop.Infrastructure.Calendar.External;

/// One VEVENT read from iCalendar text (RFC 5545). Times are UTC; all-day events are UTC-midnight dates with an
/// exclusive end. RecurrenceId (UTC "yyyyMMddTHHmmssZ" or a date) is set for occurrences the server expanded.
public sealed record ICalEvent(string Uid, string? RecurrenceId, string Summary, string? Location, string? Description,
    DateTime StartUtc, DateTime EndUtc, bool AllDay, bool Transparent, bool Cancelled, bool DeclinedByMe, bool HasRule)
{
    /// Cancelled or declined: not imported. "Show as Free" (Transparent) events ARE imported (holiday calendars mark
    /// every event transparent) and stored with CalendarEvent.IsFree, which keeps them out of every Busy check.
    public bool Skip => Cancelled || DeclinedByMe;
}

/// A small, strict iCalendar reader for what CalDAV servers return (no NuGet package): line unfolding, parameters,
/// text unescaping, DATE / DATE-TIME (UTC, floating, TZID incl. Windows zone ids such as "SE Asia Standard Time"),
/// DTEND or DURATION, TRANSP, STATUS and the user's own ATTENDEE PARTSTAT. VALARM/VTODO and other components are skipped.
/// Recurrences are expected to be expanded by the server (CalDAV &lt;expand&gt;); a VEVENT that still carries an RRULE
/// yields only its first occurrence (HasRule = true).
public static class ICalendarReader
{
    /// WIB, the office zone, for floating times and zones .NET does not know.
    public static readonly TimeSpan DefaultOffset = TimeSpan.FromHours(7);

    public static List<ICalEvent> Read(string ics, string? myEmail)
    {
        var events = new List<ICalEvent>();
        var lines = Unfold(ics);
        var vtzOffsets = new Dictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        List<ContentLine>? current = null;
        string? vtzId = null;
        foreach (var raw in lines)
        {
            if (raw.Length == 0) continue;
            var line = ContentLine.Parse(raw);
            if (line is null) continue;
            if (line.Name == "BEGIN")
            {
                var comp = line.Value.Trim().ToUpperInvariant();
                stack.Push(comp);
                if (comp == "VEVENT" && stack.Count == 2) current = [];
                continue;
            }
            if (line.Name == "END")
            {
                var comp = stack.Count > 0 ? stack.Pop() : "";
                if (comp == "VEVENT" && current is not null && stack.Count == 1)
                {
                    if (TryBuild(current, myEmail, vtzOffsets) is { } ev) events.Add(ev);
                    current = null;
                }
                if (comp == "VTIMEZONE") vtzId = null;
                continue;
            }
            var top = stack.Count > 0 ? stack.Peek() : "";
            if (top == "VEVENT" && current is not null) current.Add(line);
            else if (top == "VTIMEZONE" && line.Name == "TZID") vtzId = line.Value.Trim();
            else if (top is "STANDARD" && line.Name == "TZOFFSETTO" && vtzId is not null && ParseOffset(line.Value) is { } off)
                vtzOffsets.TryAdd(vtzId, off);
        }
        return events;
    }

    /// One broken or extreme VEVENT (dates near 9999-12-31, absurd durations) is skipped, never failing the whole account.
    private static ICalEvent? TryBuild(List<ContentLine> props, string? myEmail, IReadOnlyDictionary<string, TimeSpan> vtz)
    {
        try { return Build(props, myEmail, vtz); }
        catch (Exception ex) when (ex is ArgumentException or OverflowException or FormatException or InvalidTimeZoneException) { return null; }
    }

    private static ICalEvent? Build(List<ContentLine> props, string? myEmail, IReadOnlyDictionary<string, TimeSpan> vtz)
    {
        ContentLine? Get(string name) => props.FirstOrDefault(p => p.Name == name);
        var uid = Get("UID")?.Value.Trim();
        var dtStart = Get("DTSTART");
        if (string.IsNullOrEmpty(uid) || dtStart is null) return null;
        var start = ParseDate(dtStart, vtz);
        if (start is null) return null;
        var (startUtc, allDay) = start.Value;
        DateTime endUtc;
        if (Get("DTEND") is { } dtEnd && ParseDate(dtEnd, vtz) is { } end) endUtc = end.Utc;
        else if (Get("DURATION") is { } dur && ParseDuration(dur.Value) is { } span)
            endUtc = DateTime.MaxValue - startUtc < span ? throw new ArgumentOutOfRangeException(nameof(span)) : startUtc + span;
        else endUtc = allDay ? startUtc.AddDays(1) : startUtc;
        if (endUtc < startUtc) endUtc = startUtc;
        if (allDay && endUtc <= startUtc) endUtc = startUtc.AddDays(1);

        string? recurrenceId = null;
        if (Get("RECURRENCE-ID") is { } rid && ParseDate(rid, vtz) is { } r)
            recurrenceId = r.AllDay ? r.Utc.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : r.Utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

        var declined = false;
        if (!string.IsNullOrWhiteSpace(myEmail))
        {
            foreach (var a in props.Where(p => p.Name == "ATTENDEE"))
            {
                var addr = a.Value.Trim();
                if (addr.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) addr = addr[7..];
                if (!addr.Equals(myEmail.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(a.Param("PARTSTAT"), "DECLINED", StringComparison.OrdinalIgnoreCase)) declined = true;
            }
        }
        return new ICalEvent(uid, recurrenceId,
            Text(Get("SUMMARY")?.Value) is { Length: > 0 } s ? s : "(no title)",
            Text(Get("LOCATION")?.Value) is { Length: > 0 } l ? l : null,
            Text(Get("DESCRIPTION")?.Value) is { Length: > 0 } d ? d : null,
            startUtc, endUtc, allDay,
            string.Equals(Get("TRANSP")?.Value.Trim(), "TRANSPARENT", StringComparison.OrdinalIgnoreCase),
            string.Equals(Get("STATUS")?.Value.Trim(), "CANCELLED", StringComparison.OrdinalIgnoreCase),
            declined, Get("RRULE") is not null);
    }

    /// RFC 5545 §3.1: a CRLF followed by one space or tab continues the previous line.
    internal static List<string> Unfold(string ics)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        foreach (var l in ics.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (l.Length > 0 && (l[0] == ' ' || l[0] == '\t')) { sb.Append(l, 1, l.Length - 1); continue; }
            if (sb.Length > 0) result.Add(sb.ToString());
            sb.Clear().Append(l);
        }
        if (sb.Length > 0) result.Add(sb.ToString());
        return result;
    }

    /// TEXT value unescaping: \n \N \, \; \\.
    internal static string Text(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\\' && i + 1 < value.Length)
            {
                var n = value[++i];
                sb.Append(n is 'n' or 'N' ? '\n' : n);
            }
            else sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    internal static (DateTime Utc, bool AllDay)? ParseDate(ContentLine line, IReadOnlyDictionary<string, TimeSpan>? vtz = null)
    {
        var v = line.Value.Trim();
        var isDate = string.Equals(line.Param("VALUE"), "DATE", StringComparison.OrdinalIgnoreCase) || (v.Length == 8 && !v.Contains('T'));
        if (isDate)
        {
            return DateTime.TryParseExact(v.Length >= 8 ? v[..8] : v, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? (DateTime.SpecifyKind(d, DateTimeKind.Utc), true) : null;
        }
        var utc = v.EndsWith('Z');
        if (!DateTime.TryParseExact(utc ? v[..^1] : v, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) return null;
        if (utc) return (DateTime.SpecifyKind(local, DateTimeKind.Utc), false);
        return (ToUtc(local, line.Param("TZID"), vtz), false);
    }

    /// A local wall-clock time in TZID (IANA or Windows id) to UTC. Unknown zones use the VTIMEZONE's standard offset,
    /// else WIB.
    public static DateTime ToUtc(DateTime local, string? tzid, IReadOnlyDictionary<string, TimeSpan>? vtz = null)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (!string.IsNullOrWhiteSpace(tzid))
        {
            var id = tzid.Trim().Trim('"');
            if (FindZone(id) is { } tz)
            {
                try { return TimeZoneInfo.ConvertTimeToUtc(local, tz); }
                catch (ArgumentException) { return DateTime.SpecifyKind(local - tz.GetUtcOffset(local), DateTimeKind.Utc); }
            }
            if (vtz is not null && vtz.TryGetValue(id, out var off)) return DateTime.SpecifyKind(local - off, DateTimeKind.Utc);
        }
        return DateTime.SpecifyKind(local - DefaultOffset, DateTimeKind.Utc);
    }

    public static TimeZoneInfo? FindZone(string id)
    {
        if (id.Length is 0 or > 100) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        // Windows id on a host without the alias table (or the other way round).
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(iana); } catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(win); } catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        return null;
    }

    /// Longest DURATION taken as is; anything longer is cut to this (no event spans years).
    public static readonly TimeSpan MaxDuration = TimeSpan.FromDays(3660);

    /// RFC 5545 DURATION, e.g. PT1H30M, P1D, P2W, -PT15M (a negative duration counts as zero; huge ones are clamped).
    internal static TimeSpan? ParseDuration(string value)
    {
        var v = value.Trim().ToUpperInvariant();
        if (v.StartsWith('+')) v = v[1..];
        if (v.StartsWith('-')) return TimeSpan.Zero;
        if (!v.StartsWith('P')) return null;
        var total = TimeSpan.Zero;
        var inTime = false;
        long num = 0;
        var hasNum = false;
        foreach (var c in v[1..])
        {
            if (c == 'T') { inTime = true; continue; }
            if (char.IsAsciiDigit(c)) { num = Math.Min(num * 10 + (c - '0'), 100_000_000L); hasNum = true; continue; }
            if (!hasNum) return null;
            var n = Math.Min(num, 100_000_000L);
            total += c switch
            {
                'W' when !inTime => TimeSpan.FromDays(Math.Min(7 * n, MaxDuration.Days)),
                'D' when !inTime => TimeSpan.FromDays(Math.Min(n, MaxDuration.Days)),
                'H' when inTime => TimeSpan.FromHours(Math.Min(n, MaxDuration.TotalHours)),
                'M' when inTime => TimeSpan.FromMinutes(Math.Min(n, MaxDuration.TotalMinutes)),
                'S' when inTime => TimeSpan.FromSeconds(Math.Min(n, MaxDuration.TotalSeconds)),
                _ => TimeSpan.MinValue,
            };
            if (total < TimeSpan.Zero) return null;
            if (total > MaxDuration) total = MaxDuration;
            num = 0; hasNum = false;
        }
        return hasNum ? null : total;
    }

    private static TimeSpan? ParseOffset(string value)
    {
        var v = value.Trim();
        if (v.Length < 5 || (v[0] != '+' && v[0] != '-')) return null;
        if (!int.TryParse(v.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var h)
            || !int.TryParse(v.AsSpan(3, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var m)) return null;
        var span = new TimeSpan(h, m, 0);
        return v[0] == '-' ? -span : span;
    }
}

/// One iCalendar content line: NAME;PARAM=a;PARAM="b:c":value.
public sealed record ContentLine(string Name, IReadOnlyDictionary<string, string> Params, string Value)
{
    public string? Param(string name) => Params.TryGetValue(name, out var v) ? v : null;

    public static ContentLine? Parse(string line)
    {
        var parms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        while (i < line.Length && line[i] != ';' && line[i] != ':') i++;
        if (i == 0 || i >= line.Length) return null;
        var name = line[..i].ToUpperInvariant();
        while (i < line.Length && line[i] == ';')
        {
            var eq = line.IndexOf('=', i + 1);
            if (eq < 0) return null;
            var pname = line[(i + 1)..eq];
            var j = eq + 1;
            var sb = new StringBuilder();
            var quoted = false;
            while (j < line.Length)
            {
                var c = line[j];
                if (c == '"') { quoted = !quoted; j++; continue; }
                if (!quoted && (c == ';' || c == ':')) break;
                sb.Append(c);
                j++;
            }
            if (j >= line.Length) return null;
            parms[pname] = sb.ToString();
            i = j;
        }
        if (i >= line.Length || line[i] != ':') return null;
        return new ContentLine(name, parms, line[(i + 1)..]);
    }
}
