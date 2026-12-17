using IPop.Core.Entities;
using IPop.Infrastructure.Calendar.Holidays;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace IPop.Infrastructure.Calendar;

/// Whether someone is on leave today (#206): an event of a type with <see cref="CalendarEventType.SetChatOnLeave"/> (Cuti)
/// covers their local today (<see cref="User.TimeZoneId"/>). BackOn = the first working day after the leave run: leave events
/// that touch or are only split by a weekend or a holiday of their site count as one run. Private events never count (they
/// show only "Busy", so they must not reveal leave either), nor do events of a disabled type. TypeName/Icon/Color/ShowLabel
/// describe the type that covers today.
public sealed record LeaveStatus(bool OnLeave, DateOnly? From = null, DateOnly? Until = null, DateOnly? BackOn = null,
    string? TypeName = null, string? Icon = null, string? Color = null, bool ShowLabel = false)
{
    public static readonly LeaveStatus None = new(false);

    /// Presence "leave" (#206 part 2): only when the covering type is shown to colleagues, so a type that keeps its label
    /// hidden never reveals leave or the back-on date through presence either.
    public bool ShowsOnLeave => OnLeave && ShowLabel;
}

/// Cheap, cached reads of <see cref="LeaveStatus"/>: the person page, presence "leave" (beat, sweep, Directory) and Chat.
public interface ICalendarLeaveService
{
    Task<LeaveStatus> GetAsync(Guid userId, CancellationToken ct);
    Task<IReadOnlyDictionary<Guid, LeaveStatus>> GetManyAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct);
    /// Everyone on leave right now (only those; anyone missing is not on leave). One cached query for the whole company, so
    /// heartbeats, the presence sweep and Directory lists never query per person.
    Task<IReadOnlyDictionary<Guid, LeaveStatus>> GetEveryoneOnLeaveAsync(CancellationToken ct);
    /// Drops every cached answer: a leave-type event or an event type was saved, changed or removed.
    void Invalidate();
}

public sealed class CalendarLeaveLookup(IPopDbContext db, IMemoryCache cache, TimeProvider? clock = null) : ICalendarLeaveService
{
    /// Short enough that a new Cuti shows within a minute, long enough that a room list of 50 people is one query a minute.
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);
    private const int MaxRunDays = 120;

    private DateTime NowUtc => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    private const string GenerationKey = "cal-leave:gen";
    private static readonly object GenerationGate = new();
    private long Generation => cache.TryGetValue(GenerationKey, out long gen) ? gen : 0;

    public void Invalidate()
    {
        lock (GenerationGate) cache.Set(GenerationKey, Generation + 1);
    }

    public async Task<IReadOnlyDictionary<Guid, LeaveStatus>> GetEveryoneOnLeaveAsync(CancellationToken ct)
    {
        var now = NowUtc;
        var key = $"cal-leave:all:{Generation}:{now:yyyyMMddHH}";
        if (cache.TryGetValue(key, out IReadOnlyDictionary<Guid, LeaveStatus>? hit) && hit is not null) return hit;
        var fresh = await ComputeEveryoneAsync(db, now, ct);
        cache.Set(key, fresh, CacheFor);
        return fresh;
    }

    public async Task<LeaveStatus> GetAsync(Guid userId, CancellationToken ct) =>
        (await GetManyAsync([userId], ct)).GetValueOrDefault(userId) ?? LeaveStatus.None;

    public async Task<IReadOnlyDictionary<Guid, LeaveStatus>> GetManyAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        var now = NowUtc;
        var result = new Dictionary<Guid, LeaveStatus>();
        var missing = new List<Guid>();
        foreach (var id in userIds.Distinct())
        {
            if (cache.TryGetValue(Key(id, now), out LeaveStatus? hit) && hit is not null) result[id] = hit;
            else missing.Add(id);
        }
        if (missing.Count == 0) return result;
        var fresh = await ComputeAsync(db, missing, now, ct);
        foreach (var id in missing)
        {
            var status = fresh.GetValueOrDefault(id) ?? LeaveStatus.None;
            cache.Set(Key(id, now), status, CacheFor);
            result[id] = status;
        }
        return result;
    }

    /// Per UTC hour: a new hour (and so any new local day) never reads yesterday's answer.
    private string Key(Guid id, DateTime now) => $"cal-leave:{Generation}:{id:N}:{now:yyyyMMddHH}";

    /// The uncached "everyone on leave now": the owners of a leave event near today, then <see cref="ComputeAsync"/> for them.
    public static async Task<IReadOnlyDictionary<Guid, LeaveStatus>> ComputeEveryoneAsync(IPopDbContext db, DateTime nowUtc, CancellationToken ct)
    {
        var from = nowUtc.AddDays(-2);
        var to = nowUtc.AddDays(2);
        var owners = await db.CalendarEvents.AsNoTracking()
            .Where(e => e.MeetingId == null && e.CustomTypeId != null && e.CustomType!.SetChatOnLeave && e.CustomType.IsEnabled
                && e.Visibility != CalendarVisibility.Private && e.StartAt < to && e.EndAt > from && e.Owner.IsActive)
            .Select(e => e.OwnerId).Distinct().ToListAsync(ct);
        if (owners.Count == 0) return new Dictionary<Guid, LeaveStatus>();
        return (await ComputeAsync(db, owners, nowUtc, ct)).Where(kv => kv.Value.OnLeave).ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    /// The uncached read: one query for the people, one for their leave events, one for the holidays of their sites.
    public static async Task<Dictionary<Guid, LeaveStatus>> ComputeAsync(IPopDbContext db, IReadOnlyCollection<Guid> userIds, DateTime nowUtc, CancellationToken ct)
    {
        var result = new Dictionary<Guid, LeaveStatus>();
        if (userIds.Count == 0) return result;
        var ids = userIds.Distinct().ToList();
        var people = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => new { u.Id, u.TimeZoneId, u.SiteId }).ToListAsync(ct);
        var from = nowUtc.AddDays(-2);
        var to = nowUtc.AddDays(MaxRunDays);
        var events = await db.CalendarEvents.AsNoTracking()
            .Where(e => ids.Contains(e.OwnerId) && e.MeetingId == null && e.CustomTypeId != null && e.CustomType!.SetChatOnLeave && e.CustomType.IsEnabled
                && e.Visibility != CalendarVisibility.Private && e.StartAt < to && e.EndAt > from)
            .Select(e => new { e.OwnerId, e.StartAt, e.EndAt, e.AllDay, e.CustomType!.Name, e.CustomType.Icon, e.CustomType.Color, e.CustomType.SortOrder, e.CustomType.ShowLabelToColleagues })
            .ToListAsync(ct);
        if (events.Count == 0)
        {
            foreach (var id in ids) result[id] = LeaveStatus.None;
            return result;
        }
        var sites = people.Select(p => p.SiteId).Distinct().ToList();
        var holidayRows = await db.CompanyHolidays.AsNoTracking()
            .Where(h => !h.IsHidden && (h.SiteId == null || sites.Contains(h.SiteId)) && h.Date >= from.Date && h.Date < to.Date.AddDays(1))
            .Select(h => new { h.Date, h.SiteId }).ToListAsync(ct);
        foreach (var p in people)
        {
            var tz = ZoneOf(p.TimeZoneId);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, tz));
            var ranges = events.Where(e => e.OwnerId == p.Id)
                .Select(e => (Range: Days(e.StartAt, e.EndAt, e.AllDay, tz), e.Name, e.Icon, e.Color, e.SortOrder, e.ShowLabelToColleagues))
                .Where(r => r.Range.End > r.Range.Start).OrderBy(r => r.Range.Start).ToList();
            var cover = ranges.Where(r => r.Range.Start <= today && today < r.Range.End).OrderBy(r => r.SortOrder).FirstOrDefault();
            if (cover.Name is null) { result[p.Id] = LeaveStatus.None; continue; }
            var offDays = holidayRows.Where(h => h.SiteId == null || h.SiteId == p.SiteId).Select(h => DateOnly.FromDateTime(h.Date)).ToHashSet();
            bool Off(DateOnly d) => d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || offDays.Contains(d);
            // The run joins only ranges with the cover's label rule: a hidden-label leave type next to a Cuti must never
            // stretch the From/Until/BackOn that colleagues see (it would reveal the hidden event).
            var run = ranges.Where(r => r.ShowLabelToColleagues == cover.ShowLabelToColleagues).ToList();
            var start = run.Where(r => r.Range.Start <= today && today < r.Range.End).Min(r => r.Range.Start);
            var end = run.Where(r => r.Range.Start <= today && today < r.Range.End).Max(r => r.Range.End);
            // Grow the run while the next leave starts on or before the next working day.
            for (var guard = 0; guard < MaxRunDays; guard++)
            {
                var next = end;
                while (Off(next) && next.DayNumber - end.DayNumber < 14) next = next.AddDays(1);
                var joined = run.Where(r => r.Range.Start <= next && r.Range.End > end).Select(r => r.Range.End).DefaultIfEmpty().Max();
                if (joined == default) break;
                end = joined;
            }
            var back = end;
            for (var i = 0; i < 30 && Off(back); i++) back = back.AddDays(1);
            result[p.Id] = new LeaveStatus(true, start, end.AddDays(-1), back, cover.Name, cover.Icon, cover.Color, cover.ShowLabelToColleagues);
        }
        foreach (var id in ids) result.TryAdd(id, LeaveStatus.None);
        return result;
    }

    /// Local dates [Start, End) an event covers: all-day rows are stored as UTC-midnight dates; a timed one covers every local
    /// day it touches.
    private static (DateOnly Start, DateOnly End) Days(DateTime startUtc, DateTime endUtc, bool allDay, TimeZoneInfo tz)
    {
        if (allDay) return (DateOnly.FromDateTime(startUtc.Date), DateOnly.FromDateTime(endUtc.Date));
        var s = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(startUtc, DateTimeKind.Utc), tz);
        var e = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(endUtc, DateTimeKind.Utc), tz);
        var endDay = DateOnly.FromDateTime(e.Date);
        return (DateOnly.FromDateTime(s.Date), e.TimeOfDay == TimeSpan.Zero ? endDay : endDay.AddDays(1));
    }

    /// The user's zone (Windows or IANA id), else WIB.
    public static TimeZoneInfo ZoneOf(string? id)
    {
        foreach (var candidate in new[] { id, "SE Asia Standard Time", "Asia/Jakarta" })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try { return TimeZoneInfo.FindSystemTimeZoneById(candidate); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("WIB", TimeSpan.FromHours(7), "WIB", "WIB");
    }
}
