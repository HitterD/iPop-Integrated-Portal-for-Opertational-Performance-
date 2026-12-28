using System.Linq.Expressions;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Notifications;

public sealed record GroupFilter(string View = "all", string? Category = null, IReadOnlyCollection<NotificationTag>? Tags = null, string? Search = null,
    DateTime? Before = null, string? BeforeKey = null, int Size = 30);

/// One line of the list: everything about the same thing (NotificationDelivery.TargetKey), described by its newest notification.
public sealed record NotificationGroup(string Key, DateTime At, Guid LatestId, string Category, int UnreadCount, int UpdateCount, bool HasMention,
    IReadOnlyList<string>? Tags, string? Level, string? Needs, bool IsDone, DateTime? SnoozedUntil);

public sealed record GroupCounts(int Unread, int Needs, int Done, int Snoozed, IReadOnlyDictionary<string, int> ByCategory, IReadOnlyDictionary<string, int> ByTag);

/// Groups, filters and counts over all of a person's notifications, in SQL.
public static class NotificationGroupQuery
{
    public const string SoloPrefix = "r:";
    public static readonly string[] Views = ["all", "unread", "needs", "done", "snoozed"];

    /// Key of a notification that stands on its own.
    public static string KeyOf(string? targetKey, Guid requestId) => targetKey ?? SoloPrefix + requestId.ToString("D");

    /// The rows behind these keys.
    public static IQueryable<NotificationDelivery> WithKeys(this IQueryable<NotificationDelivery> rows, IEnumerable<string> keys)
    {
        var all = keys.Distinct().ToList();
        var solo = all.Where(k => k.StartsWith(SoloPrefix)).Select(k => Guid.TryParse(k.AsSpan(SoloPrefix.Length), out var id) ? id : Guid.Empty).ToList();
        var targets = all.Where(k => !k.StartsWith(SoloPrefix)).ToList();
        return rows.Where(d => d.TargetKey != null ? targets.Contains(d.TargetKey) : solo.Contains(d.RequestId));
    }

    private sealed class Row
    {
        public string? Key { get; init; }
        public Guid? Solo { get; init; }
        public string Category { get; init; } = "";
    }

    /// d => new Row { Key, Solo, Category }: the category is a long CASE, so it is put together from the one shared expression.
    private static readonly Expression<Func<NotificationDelivery, Row>> ToRow = BuildRow();
    private static Expression<Func<NotificationDelivery, Row>> BuildRow()
    {
        Expression<Func<NotificationDelivery, Row>> keys = d => new Row { Key = d.TargetKey, Solo = d.TargetKey == null ? d.RequestId : null, Category = "" };
        var p = NotificationCategorySql.Of.Parameters[0];
        var init = (MemberInitExpression)new Swap(keys.Parameters[0], p).Visit(keys.Body);
        return Expression.Lambda<Func<NotificationDelivery, Row>>(init.Update(init.NewExpression, init.Bindings.Select(b =>
            b.Member.Name == nameof(Row.Category) ? Expression.Bind(b.Member, NotificationCategorySql.Of.Body) : b)), p);
    }

    private sealed class Swap(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }

    /// The person's rows that a view is made of. A group with something in the list is not in Done, whatever its older rows say.
    private static IQueryable<NotificationDelivery> Base(IPopDbContext db, Guid userId, string view, DateTime now)
    {
        var mine = db.NotificationDeliveries.AsNoTracking().Where(d => d.UserId == userId);
        return view switch
        {
            "done" => mine.Where(d => d.DoneAt != null
                && (d.TargetKey == null || !db.NotificationDeliveries.Any(o => o.UserId == userId && o.TargetKey == d.TargetKey && o.DoneAt == null))),
            "snoozed" => mine.Where(d => d.DoneAt == null && d.SnoozedUntil != null && d.SnoozedUntil > now),
            _ => mine.Where(NotificationViews.Active(now)),
        };
    }

    public static async Task<(List<NotificationGroup> Items, bool HasMore)> PageAsync(IPopDbContext db, Guid userId, GroupFilter f, DateTime now, CancellationToken ct)
    {
        var size = Math.Clamp(f.Size, 1, 100);
        var rows = Base(db, userId, f.View, now);

        // A group is listed when one of its rows matches; what it says about itself always covers all of them.
        var hits = rows;
        var filtered = f.View is "unread" or "needs" || f.Category is not null || f.Tags is { Count: > 0 } || !string.IsNullOrWhiteSpace(f.Search);
        if (f.View == "unread") hits = hits.Where(NotificationViews.Unread);
        if (f.View == "needs") hits = hits.Where(NotificationViews.NeedsOpen(now));
        if (f.Category is { } category) hits = hits.Where(NotificationCategorySql.Is(category));
        if (f.Tags is { Count: > 0 } tags) hits = hits.Where(NotificationViews.Tagged(tags));
        if (!string.IsNullOrWhiteSpace(f.Search))
        {
            var term = f.Search.Trim().ToLowerInvariant();
            hits = hits.Where(d => d.Request.Title.ToLower().Contains(term) || d.Request.Body.ToLower().Contains(term));
        }

        var parts = rows.Select(d => new { d.TargetKey, Solo = d.TargetKey == null ? (Guid?)d.RequestId : null, At = d.DeliveredAt ?? d.UpdatedAt, Hit = !filtered || hits.Any(h => h.Id == d.Id) ? 1 : 0 })
            .GroupBy(r => new { r.TargetKey, r.Solo });
        if (filtered) parts = parts.Where(g => g.Sum(r => r.Hit) > 0);
        var groups = parts.Select(g => new { g.Key.TargetKey, g.Key.Solo, At = g.Max(r => r.At) });
        var skip = 0;
        if (f.Before is { } before)
        {
            before = before.Kind == DateTimeKind.Local ? before.ToUniversalTime() : DateTime.SpecifyKind(before, DateTimeKind.Utc);
            // Groups of the very same moment: go on after the one the reader has seen last.
            var same = await groups.Where(g => g.At == before).OrderBy(g => g.TargetKey).ThenBy(g => g.Solo).ToListAsync(ct);
            skip = same.FindIndex(g => KeyOf(g.TargetKey, g.Solo ?? default) == f.BeforeKey) + 1;
            groups = groups.Where(g => g.At <= before);
        }
        var page = await groups.OrderByDescending(g => g.At).ThenBy(g => g.TargetKey).ThenBy(g => g.Solo).Skip(skip).Take(size + 1).ToListAsync(ct);
        var keys = page.Take(size).Select(g => KeyOf(g.TargetKey, g.Solo ?? default)).ToList();
        if (keys.Count == 0) return ([], false);

        // Their rows, without the texts.
        var open = rows.Where(NotificationViews.NeedsOpen(now));
        var details = (await rows.WithKeys(keys).Select(d => new
        {
            d.TargetKey, d.RequestId, At = d.DeliveredAt ?? d.UpdatedAt, d.Status, d.Level, d.Needs, d.SnoozedUntil, d.Request.TagMask, d.Request.EventType, d.Request.TargetUrl,
            Open = open.Any(o => o.Id == d.Id),
        }).ToListAsync(ct)).ToLookup(d => KeyOf(d.TargetKey, d.RequestId));

        var items = new List<NotificationGroup>();
        foreach (var key in keys)
        {
            var all = details[key].OrderByDescending(d => d.At).ThenByDescending(d => d.RequestId).ToList();
            if (all.Count == 0) continue;   // deleted since the first query
            var latest = all[0];
            var levels = all.Select(d => d.Level).ToHashSet();
            items.Add(new NotificationGroup(key, latest.At, latest.RequestId, NotificationCategory.Of(latest.EventType, latest.TargetUrl),
                all.Count(d => d.Status is not (NotificationStatus.Read or NotificationStatus.Acknowledged)), all.Count,
                all.Any(d => NotificationCategory.Of(d.EventType, d.TargetUrl) == NotificationCategory.Mention),
                NotificationTags.NamesOf(all.Aggregate((short)0, (m, d) => (short)(m | d.TagMask))),
                Enum.GetValues<NotificationTag>().Select(NotificationTags.NameOf).FirstOrDefault(levels.Contains),   // strongest first
                all.FirstOrDefault(d => d.Open)?.Needs, f.View == "done", all.Max(d => d.SnoozedUntil) is { } until && until > now ? until : null));
        }
        return (items, page.Count > size);
    }

    private static IQueryable<Row> Distinct(IQueryable<NotificationDelivery> q) =>
        q.Select(d => new Row { Key = d.TargetKey, Solo = d.TargetKey == null ? d.RequestId : null, Category = "" }).Distinct();

    /// The number on the bell: groups with something unread. The same number stands beside "Unread" on /notifications.
    public static Task<int> UnreadGroupsAsync(IPopDbContext db, Guid userId, DateTime now, CancellationToken ct) =>
        Distinct(Base(db, userId, "all", now).Badge(now)).CountAsync(ct);

    /// Groups, not notifications: the numbers beside the views. Unread, categories and tags leave out what the badge leaves out.
    public static async Task<GroupCounts> CountsAsync(IPopDbContext db, Guid userId, DateTime now, CancellationToken ct)
    {
        var active = Base(db, userId, "all", now);
        var unread = active.Badge(now);
        var byTag = new Dictionary<string, int>();
        foreach (var tag in Enum.GetValues<NotificationTag>())
            byTag[NotificationTags.NameOf(tag)] = await Distinct(active.Where(NotificationViews.Unread).Where(NotificationViews.Tagged([tag]))).CountAsync(ct);
        return new GroupCounts(
            await UnreadGroupsAsync(db, userId, now, ct),
            await Distinct(active.Where(NotificationViews.NeedsOpen(now))).CountAsync(ct),
            await Distinct(Base(db, userId, "done", now)).CountAsync(ct),
            await Distinct(Base(db, userId, "snoozed", now)).CountAsync(ct),
            (await unread.Select(ToRow).Distinct().GroupBy(r => r.Category).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct)).ToDictionary(g => g.Key, g => g.Count),
            byTag);
    }
}
