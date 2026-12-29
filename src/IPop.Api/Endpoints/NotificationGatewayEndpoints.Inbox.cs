using System.Threading.RateLimiting;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// The recipient inbox query (GET /api/notifications/v1/inbox), split out of NotificationGatewayEndpoints.cs unchanged (file size).
public static partial class NotificationGatewayEndpoints
{
    public const string ExistingRateLimitPolicy = "inbox-existing";
    public const int ExistingMaxIds = 200, ExistingPerMinute = 120;

    internal static void AddExistingRateLimit(RateLimiterOptions o) => o.AddPolicy(ExistingRateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirst("nik")?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = ExistingPerMinute, Window = TimeSpan.FromMinutes(1) }));

    /// Which of these (at most 200) are still in my inbox? An open list keeps rows its filter no longer returns (read
    /// ones in Unread); this tells it which of them were really deleted.
    internal static void MapInboxExisting(IEndpointRouteBuilder v1) =>
        v1.MapPost("/inbox/existing", async (BulkNotificationActionRequest req, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            if (await GetUserIdAsync(http, db, ct) is not { } userId) return Results.Unauthorized();
            var ids = req.RequestIds ?? [];
            return ids.Count > ExistingMaxIds ? Results.BadRequest(new { message = $"Ask about at most {ExistingMaxIds} notifications at once." })
                : Results.Ok(await ExistingCoreAsync(db, userId, ids, ct));
        }).RequireAuthorization().RequireRateLimiting(ExistingRateLimitPolicy);

    /// The given requests that this user still has in the inbox.
    internal static Task<List<Guid>> ExistingCoreAsync(IPopDbContext db, Guid userId, IReadOnlyList<Guid> requestIds, CancellationToken ct) =>
        db.NotificationDeliveries.AsNoTracking().Where(d => d.UserId == userId && requestIds.Contains(d.RequestId))
            .Select(d => d.RequestId).ToListAsync(ct);

    /// The list as the Notifier may show it: no meeting passcode.
    internal static InboxListResult WithoutPasscodes(InboxListResult r) => r with { Items = r.Items.Select(WithoutPasscodes).ToList() };

    private static InboxItemRow WithoutPasscodes(InboxItemRow i) =>
        i with { Title = PasscodeMask.Title(i.Title), Body = PasscodeMask.Body(i.Body), TargetUrl = PasscodeMask.Url(i.TargetUrl) };

    /// <summary>
    /// Per-user inbox query. The delivery's request carries the event metadata (title, body,
    /// priority, event type); the delivery row carries the per-user state (read/acknowledged,
    /// channel, delivered time). Type is derived from the client's EventType so module filters
    /// (chat/mail/news/project/system) work uniformly even though event types are free-form.
    /// </summary>
    internal static async Task<InboxListResult> ListInboxCore(
        IPopDbContext db, Guid userId, string? type, string? status, int page, int pageSize, CancellationToken ct,
        string? category = null, string? search = null, bool summary = true,
        DateTime? beforeAt = null, Guid? beforeId = null, string? tag = null)
    {
        var p = Math.Max(1, page);
        var size = Math.Clamp(pageSize, 1, 100);

        var q = db.NotificationDeliveries.AsNoTracking()
            .Where(d => d.UserId == userId);

        // Category: NotificationCategory.Of as one SQL CASE (NotificationCategorySql), never every delivery in memory.
        if (!string.IsNullOrWhiteSpace(category) && NotificationCategory.All.Contains(category.Trim().ToLowerInvariant()))
            q = q.Where(NotificationCategorySql.Is(category.Trim().ToLowerInvariant()));
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLowerInvariant();
            q = q.Where(d => d.Request.Title.ToLower().Contains(term) || d.Request.Body.ToLower().Contains(term));
        }

        if (!string.IsNullOrWhiteSpace(type))
        {
            var t = type.Trim().ToLowerInvariant();
            // EF can't translate ClassifyEventType — express the same predicate with
            // string operations it supports (StartsWith), mirrored on the module naming
            // convention (chat.mention, mail.new, memo.ack, task.assigned...).
            q = t switch
            {
                "chat" => q.Where(d => d.Request.EventType.StartsWith("chat.")),
                "mail" => q.Where(d => d.Request.EventType.StartsWith("mail.")),
                "news" => q.Where(d => d.Request.EventType.StartsWith("news.") || d.Request.EventType.StartsWith("memo.")),
                "project" => q.Where(d => d.Request.EventType.StartsWith("project.") || d.Request.EventType.StartsWith("task.")),
                "system" => q.Where(d => !d.Request.EventType.StartsWith("chat.") && !d.Request.EventType.StartsWith("mail.") &&
                            !d.Request.EventType.StartsWith("news.") && !d.Request.EventType.StartsWith("memo.") &&
                            !d.Request.EventType.StartsWith("project.") && !d.Request.EventType.StartsWith("task.")),
                _ => q,
            };
        }
        if (NotificationViews.ParseTags(tag) is { Count: > 0 } tags) q = q.Where(NotificationViews.Tagged(tags));
        var now = DateTime.UtcNow;
        // Put away with Done: only when asked for.
        q = status?.Trim().ToLowerInvariant() == "done" ? q.Where(d => d.DoneAt != null) : q.Where(d => d.DoneAt == null);
        if (!string.IsNullOrWhiteSpace(status))
        {
            var s = status.Trim().ToLowerInvariant();
            q = s switch
            {
                "snoozed" => q.Where(d => d.SnoozedUntil != null && d.SnoozedUntil > now),
                "read" => q.Where(d => d.Status == NotificationStatus.Read || d.Status == NotificationStatus.Acknowledged),
                "unread" => q.Where(d => d.Status != NotificationStatus.Read && d.Status != NotificationStatus.Acknowledged && (d.SnoozedUntil == null || d.SnoozedUntil <= now)),
                "needs" => q.Where(NotificationViews.Active(now)).Where(NotificationViews.NeedsOpen(now)),
                _ => q,
            };
        }
        else
        {
            q = q.Where(d => d.SnoozedUntil == null || d.SnoozedUntil <= now);
        }

        var total = await q.CountAsync(ct);
        var unread = !summary ? 0 : await db.NotificationDeliveries.AsNoTracking().Where(d => d.UserId == userId).Badge(now).CountAsync(ct);

        // Keyset cursor pagination when beforeAt is supplied; otherwise page-based offset.
        // Deterministic ordering (timestamp DESC, RequestId DESC) prevents skipped/duplicated boundary ties.
        var pageQuery = q;
        int? remainingAfterCursor = null;
        if (beforeAt is { } cursorAt)
        {
            var utcAt = cursorAt.Kind == DateTimeKind.Local
                ? cursorAt.ToUniversalTime()
                : DateTime.SpecifyKind(cursorAt, DateTimeKind.Utc);
            pageQuery = beforeId is { } bid
                ? pageQuery.Where(d => (d.DeliveredAt ?? d.UpdatedAt) < utcAt || ((d.DeliveredAt ?? d.UpdatedAt) == utcAt && d.RequestId.CompareTo(bid) < 0))
                : pageQuery.Where(d => (d.DeliveredAt ?? d.UpdatedAt) < utcAt);
            remainingAfterCursor = await pageQuery.CountAsync(ct);
        }

        var ordered = pageQuery
            .OrderByDescending(d => d.DeliveredAt ?? d.UpdatedAt)
            .ThenByDescending(d => d.RequestId);

        var items = await InboxRowsAsync(db, (beforeAt is null ? ordered.Skip((p - 1) * size) : ordered).Take(size), ct);

        // Unread per category (snoozed excluded) for the page's sidebar: the list itself is paged. Grouped in SQL.
        var byCategory = !summary ? null : (await db.NotificationDeliveries.AsNoTracking()
            .Where(d => d.UserId == userId).Badge(now)
            .Select(NotificationCategorySql.Of).GroupBy(c => c).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct))
            .ToDictionary(g => g.Key, g => g.Count);
        var snoozedCount = !summary ? 0 : await db.NotificationDeliveries.AsNoTracking()
            .CountAsync(d => d.UserId == userId && d.DoneAt == null && d.SnoozedUntil != null && d.SnoozedUntil > now, ct);

        var hasMore = remainingAfterCursor is { } rem ? rem > items.Count : total > (p - 1) * size + items.Count;
        int? unreadGroups = !summary ? null : await NotificationGroupQuery.UnreadGroupsAsync(db, userId, now, ct);
        return new InboxListResult(items, total, unread, p, size, byCategory, snoozedCount, hasMore, unreadGroups);
    }

    /// The rows as clients get them, in the order of the query.
    private static async Task<List<InboxItemRow>> InboxRowsAsync(IPopDbContext db, IQueryable<NotificationDelivery> query, CancellationToken ct)
    {
        var rows = await query
            .Select(d => new
            {
                d.RequestId,
                d.UserId,
                d.Request.EventType,
                d.Request.Title,
                d.Request.Body,
                d.Request.Priority,
                d.Request.TargetUrl,
                Source = d.Request.Client.ClientId,
                d.DeliveredAt,
                d.UpdatedAt,
                d.Status,
                d.SnoozedUntil,
                d.Request.ActorUserId,
                d.Request.TagMask, d.Level, d.TargetKey, d.Needs, d.NeedsUntil, d.NeedsResolvedAt, d.DoneAt, d.QuietReason,
            })
            .ToListAsync(ct);

        // Who caused each row (name only: never NIK or position).
        var actorIds = rows.Where(r => r.ActorUserId != null).Select(r => r.ActorUserId!.Value).Distinct().ToList();
        var actorNames = actorIds.Count == 0 ? new Dictionary<Guid, string>()
            : await db.Users.AsNoTracking().Where(u => actorIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Name, ct);

        // A mention that was read in the chat: its line may still be unread here, but no summary counts it.
        var seen = await SeenMentions.AmongAsync(db, rows.Where(r => r.EventType == "chat.mention" && NotificationQuiet.PushHeld(r.QuietReason) is not null)
            .Select(r => (r.UserId, r.TargetUrl)).ToList(), ct);

        // Whether a chat row's room is a group: the text cannot say once the message is deleted.
        static Guid? RoomOf(string? url) => NotificationTargetKey.Of(url) is { } key && key.StartsWith("chat:") ? Guid.Parse(key.AsSpan("chat:".Length)) : null;
        var roomIds = rows.Select(r => RoomOf(r.TargetUrl)).OfType<Guid>().Distinct().ToList();
        var roomTypes = roomIds.Count == 0 ? new Dictionary<Guid, string>()
            : await db.ChatRooms.AsNoTracking().Where(c => roomIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Type, ct);

        return rows.Select(r =>
        {
            var rawAt = r.DeliveredAt ?? r.UpdatedAt;
            var atUtc = rawAt.Kind == DateTimeKind.Local ? rawAt.ToUniversalTime() : DateTime.SpecifyKind(rawAt, DateTimeKind.Utc);
            return new InboxItemRow(
                r.RequestId,
                ClassifyEventType(r.EventType),
                MeetingLinkMask.Hide(NotificationPlainText.Of(r.EventType, r.Title)),   // rows stored before links were hidden; the Notifier shows this list
                MeetingLinkMask.Hide(NotificationPlainText.Of(r.EventType, r.Body)),
                r.Source,
                atUtc,
                r.Status == NotificationStatus.Read || r.Status == NotificationStatus.Acknowledged,
                NotificationEffects.PriorityOf(r.Priority, r.TagMask, r.Level),
                r.TargetUrl,
                r.SnoozedUntil,
                r.ActorUserId,
                r.ActorUserId is { } a ? actorNames.GetValueOrDefault(a) : null,
                r.EventType,
                NotificationCategory.Of(r.EventType, r.TargetUrl),
                NotificationTags.NamesOf(r.TagMask), r.Level, r.TargetKey,
                r.Needs, Utc(r.NeedsUntil), Utc(r.NeedsResolvedAt), Utc(r.DoneAt), NotificationEffects.SoundOf(r.TagMask, r.Level), NotificationQuiet.ForClients(r.QuietReason),
                RoomType: RoomOf(r.TargetUrl) is { } room ? roomTypes.GetValueOrDefault(room) : null, PushHeld: seen.Contains((r.UserId, r.TargetUrl)) ? null : NotificationQuiet.PushHeld(r.QuietReason));
        }).ToList();
    }

    private static DateTime Utc(DateTime at) => DateTime.SpecifyKind(at, DateTimeKind.Utc);
    private static DateTime? Utc(DateTime? at) => at is { } t ? Utc(t) : null;
}
