using IPop.Application.MeetingRooms;
using IPop.Web.Components.Meetings;

namespace IPop.Web.Components.Calls;

/// Calls clarity §3: the pure rules behind the "Rooms today" board and the quick booking sheet (unit-tested).
/// The board shows 08:00–18:00 local in 30-minute cells; a cell is free when it starts now or later and no booking
/// overlaps it (back-to-back is free, same rule as the server's hall conflict check).
public static class RoomDay
{
    public const int StartHour = 8, EndHour = 18, SlotMinutes = 30;
    /// The quick sheet's one-tap lengths.
    public static readonly int[] Lengths = [30, 60, 120];

    /// A time range in UTC.
    public readonly record struct Range(DateTime Start, DateTime End)
    {
        public int Minutes => (int)Math.Round((End - Start).TotalMinutes);
    }

    /// Today's board window (08:00–18:00 local on <paramref name="localDate"/>) in UTC.
    public static Range Window(DateTime localDate, TimeZoneInfo zone) =>
        new(ToUtc(localDate.Date.AddHours(StartHour), zone), ToUtc(localDate.Date.AddHours(EndHour), zone));

    /// The free 30-minute cells of the window that start at or after <paramref name="nowUtc"/>.
    public static List<Range> FreeSlots(IEnumerable<RoomBlockDto>? blocks, Range window, DateTime nowUtc)
    {
        var list = new List<Range>();
        var now = MeetingKinds.Utc(nowUtc);
        for (var s = window.Start; s < window.End; s = s.AddMinutes(SlotMinutes))
        {
            var e = s.AddMinutes(SlotMinutes);
            if (s < now) continue;
            if (MeetingKinds.Clash(blocks, s, e) is null) list.Add(new(s, e));
        }
        return list;
    }

    /// Consecutive free cells joined: the phone's "free time" chips ("10:00–11:00").
    public static List<Range> Merge(IEnumerable<Range> slots)
    {
        var list = new List<Range>();
        foreach (var s in slots.OrderBy(x => x.Start))
        {
            if (list.Count > 0 && list[^1].End == s.Start) list[^1] = list[^1] with { End = s.End };
            else list.Add(s);
        }
        return list;
    }

    /// When the room stops being free after <paramref name="startUtc"/>: the start of the next booking, or null when
    /// nothing else is booked that day.
    public static DateTime? FreeUntil(IEnumerable<RoomBlockDto>? blocks, DateTime startUtc) =>
        (blocks ?? []).Select(b => MeetingKinds.Utc(b.StartAt)).Where(s => s >= MeetingKinds.Utc(startUtc)).Order()
            .Select(s => (DateTime?)s).FirstOrDefault();

    /// A length fits when it clashes with no booking and ends by the end of the start's local day.
    public static bool Fits(IEnumerable<RoomBlockDto>? blocks, DateTime startUtc, int minutes, TimeZoneInfo zone)
    {
        var start = MeetingKinds.Utc(startUtc);
        var end = start.AddMinutes(minutes);
        var dayEnd = ToUtc(TimeZoneInfo.ConvertTimeFromUtc(start, zone).Date.AddDays(1), zone);
        return end <= dayEnd && MeetingKinds.Clash(blocks, start, end) is null;
    }

    /// The default length for a free range: one hour when it fits, else the range itself (30 min on a single cell).
    public static int DefaultLength(Range range) => Math.Min(60, Math.Max(SlotMinutes, range.Minutes));

    /// Position of <paramref name="utc"/> on the window, 0–100 (clamped), for the CSS left/width.
    public static double Pct(DateTime utc, Range window)
    {
        var span = (window.End - window.Start).TotalMinutes;
        if (span <= 0) return 0;
        var at = (MeetingKinds.Utc(utc) - window.Start).TotalMinutes / span * 100;
        return Math.Clamp(at, 0, 100);
    }

    /// Lucide icon for a facility code.
    public static string FacilityIcon(string code) => code switch
    {
        RoomFacilities.Tv => "tv",
        RoomFacilities.Whiteboard => "presentation",
        RoomFacilities.VideoConf => "video",
        RoomFacilities.ConfMic => "mic",
        RoomFacilities.Speakerphone => "phone-call",
        _ => "circle",
    };

    /// "12 seats" / "1 seat"; null when the admin has not filled it in (never "0 seats").
    public static string? SeatsText(int? seats) => seats is > 0 and var n ? (n == 1 ? "1 seat" : $"{n} seats") : null;

    private static DateTime ToUtc(DateTime local, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone);
}
