using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Core.Presence;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Notifications;

/// What a pop-up decision needs to know about one notification. <paramref name="LevelOf"/>: per person, since a reader may not
/// take URGENT from this sender. <paramref name="BusyMutes"/>: chat and pushes are always held while Busy; the live
/// notification of other modules is held by the app itself, except URGENT, which must not break through.
public sealed record QuietFacts(string EventType, string? TargetUrl, string Priority, short TagMask, Guid? ActorId, Func<Guid, string?> LevelOf,
    bool DirectChat = false, bool BusyMutes = false);

/// Who gets no pop-up, sound or push for a notification, and why (NotificationDelivery.QuietReason). It is in their list anyway.
public static class NotificationQuiet
{
    public const string Info = NotificationViews.QuietInfo, Muted = "muted", QuietHours = "quiet_hours", Busy = "busy", Important = "important_only", Silent = "silent";

    /// Only the push was held back: the apps still get it live and decide themselves (the Notifier shows a mention during quiet
    /// hours, and what came while Busy afterwards). For the summary; clients never see these as quietReason (ForClients).
    public const string PushQuietHours = "push_quiet_hours", PushBusy = "push_busy";

    /// What the 08:00/13:00 summary counts. Not INFO, muted categories or lines that are quiet by design.
    internal static readonly string[] InSummary = [Important, QuietHours, Busy, PushQuietHours, PushBusy];

    /// The mark for a push that is held back now although the notification goes out live. Null for the rest (a muted type...).
    internal static string? PushOnly(string? reason) => reason switch { QuietHours => PushQuietHours, Busy => PushBusy, _ => null };

    /// quietReason as the apps know it: any value there means "no pop-up" to the Notifier.
    public static string? ForClients(string? reason) => reason is PushQuietHours or PushBusy ? null : reason;

    /// Why only the push was held back ("quiet_hours", "busy"): in the summary, although quietReason is empty.
    public static string? PushHeld(string? reason) => reason switch { PushQuietHours => QuietHours, PushBusy => Busy, _ => null };

    public static async Task<Dictionary<Guid, string>> ReasonsAsync(IPopDbContext db, IReadOnlyCollection<Guid> userIds, QuietFacts f, NotificationOptions options, DateTime now, CancellationToken ct)
    {
        var reasons = new Dictionary<Guid, string>();
        if (f.EventType == "chat.emergency" || userIds.Count == 0) return reasons;
        if (f.TagMask != 0) foreach (var u in userIds) if (f.LevelOf(u) == "info") reasons[u] = Info;

        var prefs = await db.NotificationPreferences.AsNoTracking()
            .Where(p => userIds.Contains(p.UserId) && (p.QuietHoursEnabled || p.MutedTypes != ""))
            .Select(p => new { Pref = p, p.User.TimeZoneId }).ToListAsync(ct);
        foreach (var x in prefs)
            if (ReasonOf(x.Pref, x.TimeZoneId, f.EventType, NotificationEffects.PriorityOf(f.Priority, f.TagMask, f.LevelOf(x.Pref.UserId)), now, f.TargetUrl) is { } why)
                reasons.TryAdd(x.Pref.UserId, why);

        var busyMatters = f.BusyMutes ? userIds : f.TagMask != 0 ? userIds.Where(u => f.LevelOf(u) == "urgent").ToList() : [];
        if (busyMatters.Count > 0)
            foreach (var u in await BusyAsync(db, busyMatters, now, ct)) reasons.TryAdd(u, Busy);

        var rest = userIds.Where(u => !reasons.ContainsKey(u) && !NotificationEffects.IsImportant(f.EventType, f.TargetUrl, f.LevelOf(u))).ToList();
        if (rest.Count == 0) return reasons;
        var personal = f.ActorId is not null && (f.DirectChat || NotificationCategory.Of(f.EventType, f.TargetUrl) == NotificationCategory.Mail);
        foreach (var u in await ImportantOnly.ActiveAsync(db, rest, options, ct))
            if (!personal || !await NotificationLeaders.IsLeaderOrVipAsync(db, u, f.ActorId!.Value, now, ct)) reasons[u] = Important;
        return reasons;
    }

    /// Users whose Busy mutes alerts right now (online, and a timed Busy not yet over).
    internal static async Task<List<Guid>> BusyAsync(IPopDbContext db, IReadOnlyCollection<Guid> userIds, DateTime now, CancellationToken ct)
    {
        var rows = await db.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id) && u.PresenceManualStatus == "busy")
            .Select(u => new { u.Id, u.PresenceLastSeenAt, u.PresenceManualStatus, u.PresenceBusyUntilUtc })
            .ToListAsync(ct);
        return rows.Where(u => PresenceStatus.IsBusy(u.PresenceLastSeenAt, u.PresenceManualStatus, u.PresenceBusyUntilUtc, now))
            .Select(u => u.Id).ToList();
    }

    /// A muted type, or quiet hours unless the event is high priority and they let important ones through; else null.
    internal static string? ReasonOf(NotificationPreference pref, string? timeZoneId, string eventType, string priority, DateTime now, string? targetUrl = null)
    {
        if (!string.IsNullOrWhiteSpace(pref.MutedTypes))
        {
            var muted = pref.MutedTypes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (NotificationCategory.IsMuted(muted, eventType, targetUrl, NotificationGatewayService.ClassifyEventType(eventType))) return Muted;
        }
        if (pref.QuietHoursEnabled && !(priority == "high" && pref.AllowImportant)
            && NotificationGatewayService.IsInQuietHours(pref, now, ZoneOf(timeZoneId))) return QuietHours;
        return null;
    }

    /// The person's time zone; WIB when they have none or it is unknown here.
    internal static TimeZoneInfo ZoneOf(string? timeZoneId)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(string.IsNullOrWhiteSpace(timeZoneId) ? "SE Asia Standard Time" : timeZoneId); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { return TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time"); }
    }

    /// Who must not be disturbed right now at all: quiet hours or Busy.
    internal static async Task<HashSet<Guid>> HeldAsync(IPopDbContext db, IReadOnlyCollection<Guid> userIds, DateTime now, CancellationToken ct)
    {
        var held = (await BusyAsync(db, userIds, now, ct)).ToHashSet();
        foreach (var x in await db.NotificationPreferences.AsNoTracking().Where(p => userIds.Contains(p.UserId) && p.QuietHoursEnabled).Select(p => new { Pref = p, p.User.TimeZoneId }).ToListAsync(ct))
            if (NotificationGatewayService.IsInQuietHours(x.Pref, now, ZoneOf(x.TimeZoneId))) held.Add(x.Pref.UserId);
        return held;
    }

    /// People whose pop-ups must not show what a notification says. Until Hide content is switched on for every module this
    /// is the old push setting, and only for chat.
    internal static async Task<HashSet<Guid>> HidesContentAsync(IPopDbContext db, IReadOnlyCollection<Guid> userIds, bool isChat, NotificationOptions options, CancellationToken ct)
    {
        if (!options.HideContentAllModules && !isChat) return [];
        var rows = db.NotificationPreferences.AsNoTracking().Where(p => userIds.Contains(p.UserId));
        rows = options.HideContentAllModules ? rows.Where(p => p.HideContent ?? !p.PushShowPreview) : rows.Where(p => !p.PushShowPreview);
        return (await rows.Select(p => p.UserId).ToListAsync(ct)).ToHashSet();
    }
}
