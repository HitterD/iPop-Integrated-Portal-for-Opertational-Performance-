using IPop.Api.Notifications;
using IPop.Application.Notifications;
using IPop.Application.Realtime;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// /api/notifications/v1/groups: the list with one row per thing (contract N2). Always the caller's own notifications.
public static partial class NotificationGatewayEndpoints
{
    public const int GroupHistoryMax = 100;

    public record GroupRow(string Key, string Category, DateTime At, int UnreadCount, int UpdateCount, bool HasMention, IReadOnlyList<string>? Tags,
        string? Level, string? Needs, bool IsDone, DateTime? SnoozedUntil, InboxItemRow Latest);
    /// Counts come with the first page only (no "before").
    public record GroupListResult(IReadOnlyList<GroupRow> Items, bool HasMore, GroupCounts? Counts);
    public record GroupHistoryResult(string Key, IReadOnlyList<InboxItemRow> Items, int Total);
    public record GroupActionRequest(string? Action, IReadOnlyList<string>? Keys, DateTime? UpTo = null, DateTime? Until = null);

    private static void MapGroups(IEndpointRouteBuilder v1)
    {
        v1.MapGet("/groups", async (string? view, string? category, string? tag, string? q, DateTime? before, string? beforeKey, int? size,
            HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            if (await GetUserIdAsync(http, db, ct) is not { } userId) return Results.Unauthorized();
            var (error, result) = await ListGroupsCore(db, userId, view, category, tag, q, before, beforeKey, size, ct);
            if (result is null) return Results.BadRequest(new { message = error });
            return Results.Ok(InAppClient.Is(http) ? result : result with { Items = result.Items.Select(g => g with { Latest = WithoutPasscodes(g.Latest) }).ToList() });
        }).RequireAuthorization();

        v1.MapGet("/groups/{key}", async (string key, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            if (await GetUserIdAsync(http, db, ct) is not { } userId) return Results.Unauthorized();
            var result = await GroupHistoryCore(db, userId, key, ct);
            if (result is null) return Results.NotFound();
            return Results.Ok(InAppClient.Is(http) ? result : result with { Items = result.Items.Select(WithoutPasscodes).ToList() });
        }).RequireAuthorization();

        v1.MapPost("/groups/actions", async (GroupActionRequest req, HttpContext http, IPopDbContext db, IRealtime realtime, CancellationToken ct) =>
        {
            if (await GetUserIdAsync(http, db, ct) is not { } userId) return Results.Unauthorized();
            var (error, updated) = await GroupActionCore(db, userId, req, ct);
            if (error is not null) return Results.BadRequest(new { message = error });
            if (updated > 0) await NotifyChangedAsync(http, realtime, ct);
            return Results.Ok(new { updated });
        }).RequireAuthorization();
    }

    internal static async Task<(string? Error, GroupListResult? Result)> ListGroupsCore(IPopDbContext db, Guid userId, string? view, string? category, string? tag, string? search,
        DateTime? before, string? beforeKey, int? size, CancellationToken ct)
    {
        view = string.IsNullOrWhiteSpace(view) ? "all" : view.Trim().ToLowerInvariant();
        if (!NotificationGroupQuery.Views.Contains(view)) return ("Unknown view.", null);
        category = string.IsNullOrWhiteSpace(category) ? null : category.Trim().ToLowerInvariant();
        if (category is not null && !NotificationCategory.All.Contains(category)) return ("Unknown category.", null);
        var tags = NotificationViews.ParseTags(tag);
        if (tags.Count == 0 && !string.IsNullOrWhiteSpace(tag)) return ("Unknown tag.", null);

        var now = DateTime.UtcNow;
        var (groups, more) = await NotificationGroupQuery.PageAsync(db, userId, new GroupFilter(view, category, tags, search, before, beforeKey, size ?? 30), now, ct);
        var ids = groups.Select(g => g.LatestId).ToList();
        var latest = (await InboxRowsAsync(db, db.NotificationDeliveries.AsNoTracking().Where(d => d.UserId == userId && ids.Contains(d.RequestId)), ct)).ToDictionary(r => r.Id);
        var items = groups.Where(g => latest.ContainsKey(g.LatestId)).Select(g => new GroupRow(g.Key, g.Category, Utc(g.At), g.UnreadCount, g.UpdateCount, g.HasMention, g.Tags,
            g.Level, g.Needs, g.IsDone, Utc(g.SnoozedUntil), latest[g.LatestId])).ToList();
        return (null, new GroupListResult(items, more, before is null ? await NotificationGroupQuery.CountsAsync(db, userId, now, ct) : null));
    }

    internal static async Task<GroupHistoryResult?> GroupHistoryCore(IPopDbContext db, Guid userId, string key, CancellationToken ct)
    {
        var rows = db.NotificationDeliveries.AsNoTracking().Where(d => d.UserId == userId).WithKeys([key]);
        var total = await rows.CountAsync(ct);
        return total == 0 ? null : new GroupHistoryResult(key,
            await InboxRowsAsync(db, rows.OrderByDescending(d => d.DeliveredAt ?? d.UpdatedAt).ThenByDescending(d => d.RequestId).Take(GroupHistoryMax), ct), total);
    }

    internal static async Task<(string? Error, int Updated)> GroupActionCore(IPopDbContext db, Guid userId, GroupActionRequest req, CancellationToken ct)
    {
        var (action, keys, now) = (req.Action?.Trim().ToLowerInvariant() ?? "", req.Keys ?? [], DateTime.UtcNow);
        if (!NotificationGroupActions.All.Contains(action)) return ("Unknown action.", 0);
        if (keys.Count is 0 or > NotificationGroupActions.MaxKeys || keys.Any(string.IsNullOrEmpty)) return ($"Send 1 to {NotificationGroupActions.MaxKeys} keys.", 0);
        DateTime? until = null;
        if (action == "snooze")
        {
            until = req.Until is { } u ? u.Kind == DateTimeKind.Local ? u.ToUniversalTime() : Utc(u) : null;
            if (until is null || until <= now) return ("Snooze needs a time in the future.", 0);
        }
        return (null, await NotificationGroupActions.ApplyAsync(db, userId, action, keys, req.UpTo, until, now, ct));
    }
}
