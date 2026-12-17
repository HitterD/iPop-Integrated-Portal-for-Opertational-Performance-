using System.Globalization;
using CalendarPage = IPop.Web.Pages.Calendar;

namespace IPop.Web.Components.Calendar;

/// One chip on the Day/Week grid. Item is null for the "+N more" marker that stands in for columns beyond MaxCols.
public sealed record Placed(CalendarPage.FeedItem? Item, double Top, double Height, int Col, int Cols, int Hidden = 0);

/// Pure layout rules of the Calendar page (#109): chip columns, short events, scroll start, per-range counts.
/// Kept out of the page so they can be tested without rendering it.
public static class CalendarLayout
{
    public const double HourPx = 48;
    /// A chip is at least 22px tall (24 less the 2px gap) so one line of text always fits.
    public const double MinChipPx = 24;
    /// Under this height a chip shows a single "09:00 Title" line.
    public const double OneLinePx = 34;
    /// From this height Day view adds a subtitle / location line.
    public const double DetailPx = 60;

    /// Week columns are ~180px wide, so 3 parallel events are unreadable there; Day has ~1250px.
    public static int MaxCols(string view) => view == "day" ? 4 : 2;

    public static bool IsOneLine(double height) => height < OneLinePx;

    /// Timed items for one day, clipped to the day, laid out in side-by-side columns per overlap cluster.
    public static List<Placed> Place(IEnumerable<CalendarPage.FeedItem> timedItems, DateTime day, int maxCols)
    {
        var dayEnd = day.AddDays(1);
        var timed = timedItems
            .Select(i => (Item: i, S: i.Start < day ? day : i.Start, E: i.End > dayEnd ? dayEnd : (i.End <= i.Start ? i.Start.AddMinutes(30) : i.End)))
            .OrderBy(x => x.S).ThenByDescending(x => x.E).ToList();
        var placed = new List<Placed>();
        var cluster = new List<(CalendarPage.FeedItem Item, DateTime S, DateTime E, int Col)>();
        var clusterEnd = DateTime.MinValue;

        void Flush()
        {
            var cols = cluster.Count == 0 ? 1 : cluster.Max(c => c.Col) + 1;
            var overflow = cols > maxCols;
            var shown = overflow ? maxCols : cols;
            foreach (var c in cluster)
            {
                if (overflow && c.Col >= maxCols - 1) continue;
                var top = (c.S - day).TotalHours * HourPx;
                var height = Math.Max((c.E - c.S).TotalHours * HourPx, MinChipPx);
                placed.Add(new Placed(c.Item, top, height - 2, c.Col, shown));
            }
            if (overflow)
            {
                // Too many parallel items to read: collapse the rest into one marker spanning the cluster.
                var rest = cluster.Where(c => c.Col >= maxCols - 1).ToList();
                var s = rest.Min(c => c.S); var e = rest.Max(c => c.E);
                placed.Add(new Placed(null, (s - day).TotalHours * HourPx, Math.Max((e - s).TotalHours * HourPx, MinChipPx) - 2, maxCols - 1, shown, rest.Count));
            }
            cluster.Clear();
        }

        foreach (var x in timed)
        {
            if (cluster.Count > 0 && x.S >= clusterEnd) Flush();
            var used = cluster.Where(c => c.E > x.S).Select(c => c.Col).ToHashSet();
            var col = 0;
            while (used.Contains(col)) col++;
            cluster.Add((x.Item, x.S, x.E, col));
            if (x.E > clusterEnd || cluster.Count == 1) clusterEnd = cluster.Max(c => c.E);
        }
        Flush();
        return placed;
    }

    /// Where the hour grid starts: 30 minutes before the working day, so the label of its first hour is whole.
    /// When today is on screen and now is outside working hours, one hour before now (so the now line is visible).
    public static double InitialScrollPx(CalendarDisplay display, bool todayVisible, DateTime now)
    {
        var startMin = Math.Max(0, display.WorkStartMin - 30);
        var nowMin = now.Hour * 60 + now.Minute;
        if (todayVisible && (nowMin < display.WorkStartMin || nowMin >= display.WorkEndMin)) startMin = Math.Max(0, nowMin - 60);
        return startMin / 60.0 * HourPx;
    }

    /// Items of one source that fall in [from, to): the number beside a source in "Show on my calendar".
    public static int CountInRange(IEnumerable<CalendarPage.FeedItem> items, string source, DateTime from, DateTime to) =>
        items.Count(i => i.Source == source && i.Start < to && (i.End > from || (i.End == i.Start && i.Start >= from)));

    /// Start of the 30-minute slot at index (0..47) of a day. A slot already past opens at the next full hour instead.
    public static DateTime SlotStart(DateTime day, int half, DateTime now)
    {
        var start = day.Date.AddMinutes(half * 30);
        return start < now ? Meetings.CalendarKinds.DefaultStart(now, now.Date) : start;
    }

    /// The form's range after a drag from startMin to endMin (minutes from midnight; the last slot ends at 1440). One day only:
    /// a range reaching midnight ends at 23:59 of the same day, like every other new event.
    public static (DateTime Start, DateTime End) DragRange(DateTime day, int startMin, int endMin, DateTime now)
    {
        var start = day.Date.AddMinutes(startMin);
        var end = day.Date.AddMinutes(endMin);
        if (start < now) { start = SlotStart(day, startMin / 30, now); end = start.AddMinutes(Math.Max(30, endMin - startMin)); }
        if (end.Date != start.Date) end = start.Date.AddHours(23).AddMinutes(59);
        return (start, end);
    }

    /// "New event" / N / the phone button: the next free hour today, 09:00 of the day being looked at, and never in the past.
    public static DateTime NewEventStart(DateTime now, DateTime baseDay)
    {
        var start = Meetings.CalendarKinds.DefaultStart(now, baseDay);
        return start < now ? Meetings.CalendarKinds.DefaultStart(now, now.Date) : start;
    }

    public static bool IsPast(DateTime day, int half, DateTime now) => day.Date.AddMinutes(half * 30 + 30) <= now;

    /// "09:30" ghost / label of a slot.
    public static string SlotLabel(int half) => $"{half / 2:00}:{half % 2 * 30:00}";

    /// ISO week number for the small "W51" beside the range label.
    public static int WeekNumber(DateTime d) => ISOWeek.GetWeekOfYear(d);

    /// How many chips a Month cell of this pixel height holds (day number row 34px and the 20px "+N more" row reserved; a chip is 24px with its gap).
    public static int MonthChipCap(double cellHeight) => Math.Clamp((int)Math.Floor((cellHeight - 34 - 20) / 24), 1, 8);

    /// Mini calendar dots: 0 none, 1-2 events one dot, 3 or more two dots.
    public static int MiniDots(int count) => count switch { 0 => 0, < 3 => 1, _ => 2 };

    /// "45m", "1h", "1h 30m" under an Agenda time; null for all-day items and points in time.
    public static string? DurationLabel(CalendarPage.FeedItem i)
    {
        if (i.AllDay || i.End <= i.Start || (i.End - i.Start).TotalHours >= 24) return null;
        var m = (int)Math.Round((i.End - i.Start).TotalMinutes);
        return m < 60 ? $"{m}m" : m % 60 == 0 ? $"{m / 60}h" : $"{m / 60}h {m % 60}m";
    }

    /// The Agenda sub-line: the kind ("Meeting room · Robusta", "Voice call", "In person · Ruang ICT") or the source, then people / place.
    public static string AgendaSub(CalendarPage.FeedItem i)
    {
        if (i.OwnerNik is not null) return $"{i.Subtitle} · Followed"; // a followed person's block: their name
        var kind = i.MeetingKind switch
        {
            "room" => "Meeting room" + (Meetings.MeetingKinds.RoomName(i.RoomKey) is { Length: > 0 } rn ? $" · {rn}" : ""),
            "voice" => "Group call",
            "inperson" => "In person",
            "event" when i.Source is "meetings" or "personal" => "Event",
            // Connected calendars (#110): the subtitle already says "MDaemon · Calendar · Read-only".
            _ when i.Source.StartsWith("ext-", StringComparison.Ordinal) => "",
            _ => CalendarPage.SourceLabel(i.Source),
        };
        return string.Join(" · ", new[] { kind, i.Subtitle, i.Location }.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());
    }
}
