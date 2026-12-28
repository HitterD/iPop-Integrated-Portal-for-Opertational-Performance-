using IPop.Application.Rbac;
namespace IPop.Application.Calendar;

/// Module read grants; personal entries and holidays are always available.
public sealed record CalendarFeedAccess(bool Projects, bool Mail, bool Chat, bool News, bool Tickets = true, bool Notes = true)
{
    public static readonly CalendarFeedAccess All = new(true, true, true, true, true, true);
    public static async Task<CalendarFeedAccess> ForAsync(IPermissionEvaluator perms, Guid userId, CancellationToken ct) => new(
        await perms.IsAllowedAsync(userId, "projects.read", null, ct),
        await perms.IsAllowedAsync(userId, "mail.read", null, ct),
        await perms.IsAllowedAsync(userId, "chat.read", null, ct),
        await perms.IsAllowedAsync(userId, "news.read", null, ct),
        await perms.IsAllowedAsync(userId, "tickets.read", null, ct),
        await perms.IsAllowedAsync(userId, "notes.read", null, ct));
}

/// A calendar entry shared by the calendar API and dashboard. Kind = feed sub-type (icon/colour); MeetingKind = the
/// meeting's voice | room | inperson (v3 §1) and RoomKey its hall room, for meeting items only.
/// ExtKey: "ext:{accountId}:{calendar}" for events imported from a connected calendar (#110), the rail's per-calendar toggle.
/// IsHoliday: a national/company holiday or an event of a connected holiday calendar; the grid shows it as a red label on the date.
public record CalendarFeedItem(string Id, string Source, string Kind, string Title, DateTime StartAt, DateTime EndAt, bool AllDay,
    string? Url, string? Subtitle, Guid? EventId, Guid? MeetingId, string? Rsvp, bool CanEdit, string? Location, string? Link,
    string? Visibility = null, string? MeetingKind = null, string? RoomKey = null, string? ExtKey = null, bool IsHoliday = false,
    EventTypeTag? Type = null);

/// The Admin event type of an entry (#206): Cuti, Sakit, Dinas luar, WFH or a custom one. Slug is a CSS-safe key, Color "#rrggbb".
/// CountsAsBusy false = Free for everyone else (WFH).
public record EventTypeTag(string Slug, string Name, string Icon, string Color, bool CountsAsBusy = true);
