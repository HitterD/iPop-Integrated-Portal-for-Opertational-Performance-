using System.Linq.Expressions;
using IPop.Application.Notifications;
using IPop.Core.Entities;

namespace IPop.Infrastructure.Notifications;

/// The same questions about a delivery everywhere they are asked (badge, inbox, groups, Needs action), as SQL.
public static class NotificationViews
{
    public const string QuietInfo = "info";

    /// In the list now: not put away with Done and not snoozed.
    public static Expression<Func<NotificationDelivery, bool>> Active(DateTime now) =>
        d => d.DoneAt == null && (d.SnoozedUntil == null || d.SnoozedUntil <= now);

    public static readonly Expression<Func<NotificationDelivery, bool>> Unread =
        d => d.Status != NotificationStatus.Read && d.Status != NotificationStatus.Acknowledged;

    /// Counts for the badge: unread and in the list, except mail tagged INFO.
    public static IQueryable<NotificationDelivery> Badge(this IQueryable<NotificationDelivery> rows, DateTime now) =>
        rows.Where(Active(now)).Where(Unread).Where(d => d.QuietReason == null || d.QuietReason != QuietInfo);

    /// Still waits for something. Nobody can answer a message or finish a task that was deleted.
    public static Expression<Func<NotificationDelivery, bool>> NeedsOpen(DateTime now) =>
        d => d.Needs != null && d.NeedsResolvedAt == null && (d.NeedsUntil == null || d.NeedsUntil > now)
            && d.Request.Body != NotificationCleanup.DeletedText && d.Request.Body != NotificationCleanup.TaskDeletedText;

    /// Carries the tag, or counts as it.
    public static Expression<Func<NotificationDelivery, bool>> Tagged(IReadOnlyCollection<NotificationTag> tags)
    {
        var mask = (int)NotificationTags.MaskOf(tags);
        var names = tags.Select(NotificationTags.NameOf).ToList();
        return d => (d.Request.TagMask & mask) != 0 || names.Contains(d.Level!);
    }

    /// "urgent,sign" → tags; unknown names are dropped.
    public static List<NotificationTag> ParseTags(string? tags) =>
        (tags ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(t => t.ToLowerInvariant())
            .SelectMany(t => Enum.GetValues<NotificationTag>().Where(x => NotificationTags.NameOf(x) == t)).Distinct().ToList();
}
