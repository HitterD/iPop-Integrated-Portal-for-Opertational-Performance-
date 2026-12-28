using Microsoft.EntityFrameworkCore;

namespace IPop.Tests;

/// A booking start that is always valid under the room limits (same office day, not past, within 60 days):
/// tomorrow 09:00 Asia/Jakarta, as UTC. `UtcNow + 2 h` crossed midnight when tests ran after 22:00 WIB.
internal static class SafeBookingTime
{
    public static DateTime Start => DateTime.SpecifyKind(DateTime.UtcNow.AddHours(7).Date.AddDays(1).AddHours(2), DateTimeKind.Utc);

    /// An end time <paramref name="ago"/> before now that is still today at the office: a booking that ended before
    /// midnight WIB never holds a room again, so right after midnight the end moves closer to now.
    public static DateTime EndedToday(TimeSpan ago)
    {
        var now = DateTime.UtcNow;
        var midnight = IPop.Infrastructure.Hall.RoomAccess.DayStartUtc(now);
        return now - ago > midnight ? now - ago : midnight + (now - midnight) / 2;
    }

    /// For tests that must book relative to the real "now" (running meetings, join windows, "Use now"): a room booking
    /// may not cross the booker's local midnight, so give these bookers a zone where it is midday. Call after AddUser.
    public static void BookFromMidday(TestDb t, params Guid[] bookers)
    {
        var zone = MiddayZoneId();
        using var db = t.Verify();
        db.Users.Where(u => bookers.Contains(u.Id)).ExecuteUpdate(x => x.SetProperty(u => u.TimeZoneId, zone));
    }

    /// A time zone where it is now 09–14 local (whole-hour offsets, no DST), so a "now ± a few hours" booking stays on one
    /// local day. Fixed IANA ids that both Linux (CI) and Windows (.NET ICU) resolve; the system list differs between them.
    private static string MiddayZoneId()
    {
        string[] zones = ["Pacific/Kiritimati", "Pacific/Tongatapu", "Pacific/Fiji", "Pacific/Noumea", "Australia/Brisbane",
            "Asia/Tokyo", "Asia/Shanghai", "Asia/Jakarta", "Asia/Dhaka", "Asia/Karachi", "Asia/Dubai", "Europe/Moscow",
            "Africa/Nairobi", "Africa/Johannesburg", "Africa/Lagos", "Atlantic/Reykjavik", "Atlantic/Cape_Verde",
            "America/Noronha", "America/Sao_Paulo", "America/Puerto_Rico", "America/Panama", "America/Regina",
            "America/Phoenix", "Pacific/Pitcairn", "America/Anchorage", "Pacific/Honolulu", "Pacific/Pago_Pago"];
        var now = DateTime.UtcNow;
        foreach (var id in zones)
        {
            TimeZoneInfo z;
            try { z = TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { continue; }
            if (TimeZoneInfo.ConvertTimeFromUtc(now, z).Hour is >= 9 and <= 14) return id;
        }
        throw new InvalidOperationException("No midday time zone found for the room-booking tests.");
    }
}
