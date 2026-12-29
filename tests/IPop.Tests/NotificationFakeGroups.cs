using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;

namespace IPop.Tests;

/// One stored notification of the /notifications page tests. Rows with the same Key are one group.
internal class FakeRow
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? GroupKey { get; init; }
    public string Key => GroupKey ?? $"r:{Id:D}";
    public string Type { get; init; } = "mail";
    public string EventType { get; init; } = "mail.new";
    public string Category { get; init; } = "mail";
    public string Title { get; init; } = "";
    public string Body { get; init; } = "";
    public string Source { get; init; } = "mail";
    public DateTime At { get; init; } = DateTime.UtcNow;
    public bool IsRead { get; set; }
    public bool IsDone { get; set; }
    public string Priority { get; init; } = "normal";
    public string? TargetUrl { get; init; }
    public DateTime? SnoozedUntil { get; set; }
    public string? ActorName { get; init; }
    public Guid? ActorId { get; init; }
    public string? RoomType { get; init; }
    public List<string> Tags { get; init; } = [];
    public string? Needs { get; init; }
    public DateTime? NeedsUntil { get; init; }

    public object Latest => new
    {
        id = Id, type = Type, title = Title, body = Body, source = Source, at = At, isRead = IsRead, priority = Priority,
        targetUrl = TargetUrl, snoozedUntil = SnoozedUntil, actorId = ActorId, actorName = ActorName, eventType = EventType,
        category = Category, roomType = RoomType, doneAt = IsDone ? At : (DateTime?)null,
        needs = Needs, needsUntil = NeedsUntil,
    };
}

/// What the page asks of /api/notifications/v1: groups, their actions and the tag filter — the rules of NotificationGroupQuery
/// and NotificationGroupActions in a few lines.
internal static class FakeGroups
{
    public static bool IsGroupsPath(string path) => path.StartsWith("/api/notifications/v1/groups") || path == "/api/notifications/v1/preferences/focus";

    public static HttpResponseMessage Json(object payload) => new(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };

    private static bool Snoozed(FakeRow r) => r.SnoozedUntil is { } s && s > DateTime.UtcNow;

    public static HttpResponseMessage List<T>(IEnumerable<T> all, Uri uri, bool paged = false) where T : FakeRow
    {
        var q = HttpUtility.ParseQueryString(uri.Query);
        var rows = all.ToList();
        var view = q["view"] ?? "all";
        var active = rows.Where(r => !r.IsDone && !Snoozed(r)).ToList();
        IEnumerable<FakeRow> scope = view switch
        {
            "done" => rows.Where(r => r.IsDone),
            "snoozed" => rows.Where(r => !r.IsDone && Snoozed(r)),
            _ => active,
        };
        var tags = (q["tag"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
        bool Hit(FakeRow r) => (view != "unread" || !r.IsRead) && (view != "needs" || r.Needs != null)
            && (q["category"] is not { } c || r.Category == c)
            && (tags.Length == 0 || r.Tags.Any(t => tags.Contains(t.ToLowerInvariant())))
            && (q["q"] is not { } term || r.Title.Contains(term, StringComparison.OrdinalIgnoreCase) || r.Body.Contains(term, StringComparison.OrdinalIgnoreCase));

        var groups = scope.GroupBy(r => r.Key).Where(g => g.Any(Hit)).Select(g =>
        {
            var latest = g.OrderByDescending(r => r.At).ThenByDescending(r => r.Id).First();
            return new
            {
                key = g.Key, category = latest.Category, at = g.Max(r => r.At), unreadCount = g.Count(r => !r.IsRead), updateCount = g.Count(),
                hasMention = g.Any(r => r.Category == "mention"), tags = g.SelectMany(r => r.Tags).Distinct().ToList(),
                needs = g.Select(r => r.Needs).FirstOrDefault(n => n != null), isDone = view == "done",
                snoozedUntil = g.Max(r => r.SnoozedUntil), latest = latest.Latest,
            };
        }).OrderByDescending(g => g.at).ThenBy(g => g.key, StringComparer.Ordinal).ToList();

        var page = groups;
        var hasMore = false;
        if (paged)
        {
            if (DateTime.TryParse(q["before"], null, System.Globalization.DateTimeStyles.RoundtripKind, out var before))
                page = groups.Where(g => g.at < before || (g.at == before && string.CompareOrdinal(g.key, q["beforeKey"]) > 0)).ToList();
            var size = int.Parse(q["size"] ?? "30");
            hasMore = page.Count > size;
            page = page.Take(size).ToList();
        }

        int Keys(IEnumerable<FakeRow> set) => set.Select(r => r.Key).Distinct().Count();
        var unread = active.Where(r => !r.IsRead).ToList();
        return Json(new
        {
            items = page,
            hasMore,
            counts = q["before"] is not null ? null : new
            {
                unread = Keys(unread),
                needs = Keys(active.Where(r => r.Needs != null)),
                done = Keys(rows.Where(r => r.IsDone)),
                snoozed = Keys(rows.Where(r => !r.IsDone && Snoozed(r))),
                byCategory = unread.GroupBy(r => r.Category).ToDictionary(g => g.Key, g => Keys(g)),
                byTag = unread.SelectMany(r => r.Tags.Select(t => (Tag: t.ToLowerInvariant(), Row: r))).GroupBy(x => x.Tag).ToDictionary(g => g.Key, g => g.Count()),
            },
        });
    }

    /// What the bell reads (NotificationState): the newest rows and the number of unread groups.
    public static HttpResponseMessage Inbox<T>(IEnumerable<T> all) where T : FakeRow
    {
        var rows = all.Where(r => !r.IsDone && !Snoozed(r)).OrderByDescending(r => r.At).ToList();
        var unread = rows.Where(r => !r.IsRead).ToList();
        return Json(new
        {
            items = rows.Take(6).Select(r => r.Latest), totalCount = rows.Count, unreadCount = unread.Count, page = 1, pageSize = 6,
            unreadGroups = unread.Select(r => r.Key).Distinct().Count(),
        });
    }

    public sealed record Action(string Name, List<string> Keys, DateTime? UpTo, DateTime? Until);

    public static async Task<Action> ReadActionAsync(HttpRequestMessage req, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
        var r = doc.RootElement;
        DateTime? Time(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetDateTime() : null;
        return new(r.GetProperty("action").GetString()!, r.GetProperty("keys").EnumerateArray().Select(k => k.GetString()!).ToList(), Time("upTo"), Time("until"));
    }

    public static HttpResponseMessage Apply<T>(List<T> rows, Action a) where T : FakeRow
    {
        var hit = rows.Where(r => a.Keys.Contains(r.Key) && (a.UpTo is null || r.At <= a.UpTo)).ToList();
        switch (a.Name)
        {
            case "read": hit.ForEach(r => r.IsRead = true); break;
            case "unread":
                hit.ForEach(r => r.IsDone = false);
                foreach (var g in hit.GroupBy(r => r.Key)) g.OrderByDescending(r => r.At).First().IsRead = false;
                break;
            case "done": hit.ForEach(r => r.IsDone = true); break;
            case "undone": hit.ForEach(r => r.IsDone = false); break;
            case "snooze": hit.ForEach(r => r.SnoozedUntil = a.Until); break;
            case "unsnooze": hit.ForEach(r => r.SnoozedUntil = null); break;
            case "delete": rows.RemoveAll(r => hit.Contains(r)); break;
        }
        return Json(new { updated = hit.Count });
    }
}
