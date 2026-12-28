using IPop.Application.News;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.News;

// Reader feed: list, counts and per-user read/bookmark state (split out of NewsService.cs).
public sealed partial class NewsService
{
    public async Task<PagedResult<NewsSummaryDto>> ListAsync(Guid viewerId, NewsListFilter filter, CancellationToken ct)
    {
        var page = Math.Max(1, filter.Page);
        var size = Math.Clamp(filter.PageSize, 1, 100);
        var now = DateTime.UtcNow;
        var canManage = await CanManageAsync(viewerId, ct);
        var view = filter.View?.Trim().ToLowerInvariant();

        IQueryable<NewsPost> q = db.NewsPosts.AsNoTracking();

        if (canManage && view == "drafts")
            // Legacy pending/rejected rows surface as drafts: there is no approval step anymore.
            q = q.Where(x => x.Status != "published");
        else if (canManage && view == "scheduled")
            q = q.Where(x => x.Status == "published" && x.PublishAt != null && x.PublishAt > now);
        else if (canManage && !string.IsNullOrWhiteSpace(filter.Status))
            q = q.Where(x => x.Status == filter.Status.ToLowerInvariant().Trim());
        else
        {
            // Reader feed (also the manager's default feed): live published posts only.
            q = q.Where(x => x.Status == "published");
            if (!(canManage && filter.IncludeScheduled))
                q = q.Where(x => x.PublishAt == null || x.PublishAt <= now);
        }

        if (!string.IsNullOrWhiteSpace(filter.Type))
        {
            var type = filter.Type.ToLowerInvariant().Trim();
            q = type == "condolence" ? q.Where(x => x.Type == "condolence" || x.Type == "duka") : q.Where(x => x.Type == type);
        }
        if (filter.PinnedOnly == true) q = q.Where(x => x.IsPinned);
        if (filter.RequiresAckOnly == true)
        {
            var acked = db.NewsAcknowledgements.Where(a => a.UserId == viewerId).Select(a => a.NewsPostId);
            q = q.Where(x => x.RequiresAcknowledgement && !acked.Contains(x.Id));
        }
        if (view == "unread")
        {
            var read = db.NewsReads.Where(r => r.UserId == viewerId && r.ReadAt != null).Select(r => r.NewsPostId);
            q = q.Where(x => !read.Contains(x.Id));
        }
        else if (view == "saved")
        {
            var saved = db.NewsBookmarks.Where(b => b.UserId == viewerId).Select(b => b.NewsPostId);
            q = q.Where(x => saved.Contains(x.Id));
        }
        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var pat = $"%{filter.Search.Trim().Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_")}%";
            // ILike is Postgres-only; SQLite in-memory (TestDb) needs LIKE fallback
            var useNpgsql = db.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL";
            q = useNpgsql
                ? q.Where(x => EF.Functions.ILike(x.Title, pat, @"\") || EF.Functions.ILike(x.Body, pat, @"\") || EF.Functions.ILike(x.Author.Name, pat, @"\"))
                : q.Where(x => EF.Functions.Like(x.Title, pat, @"\") || EF.Functions.Like(x.Body, pat, @"\") || EF.Functions.Like(x.Author.Name, pat, @"\"));
        }

        // HR/Admin see every post; readers only what targeting grants them.
        if (!canManage)
        {
            var visibleIds = await VisiblePostIdsAsync(viewerId, ct);
            q = q.Where(x => visibleIds.Contains(x.Id));
        }

        var total = await q.CountAsync(ct);
        var sort = filter.Sort?.Trim().ToLowerInvariant();
        IOrderedQueryable<NewsPost> ordered = sort switch
        {
            "oldest" => q.OrderBy(x => x.PublishedAt ?? x.CreatedAt),
            "mostread" => q.OrderByDescending(x => db.NewsReads.Count(r => r.NewsPostId == x.Id)).ThenByDescending(x => x.PublishedAt ?? x.CreatedAt),
            _ => q.OrderByDescending(x => x.IsPinned).ThenByDescending(x => x.PublishedAt ?? x.CreatedAt),
        };
        var items = await ordered
            .Skip((page - 1) * size).Take(size)
            .Include(x => x.Author)
            .Include(x => x.Targets)
            .ToListAsync(ct);

        var postIds = items.Select(x => x.Id).ToList();
        var ackedIds = new HashSet<Guid>(await db.NewsAcknowledgements.AsNoTracking()
            .Where(a => postIds.Contains(a.NewsPostId) && a.UserId == viewerId)
            .Select(a => a.NewsPostId).ToListAsync(ct));
        var readIds = new HashSet<Guid>(await db.NewsReads.AsNoTracking()
            .Where(r => postIds.Contains(r.NewsPostId) && r.UserId == viewerId && r.ReadAt != null)
            .Select(r => r.NewsPostId).ToListAsync(ct));
        var savedIds = new HashSet<Guid>(await db.NewsBookmarks.AsNoTracking()
            .Where(b => postIds.Contains(b.NewsPostId) && b.UserId == viewerId)
            .Select(b => b.NewsPostId).ToListAsync(ct));
        var views = await db.NewsReads.AsNoTracking().Where(r => postIds.Contains(r.NewsPostId))
            .GroupBy(r => r.NewsPostId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var files = await db.NewsAttachments.AsNoTracking()
            .Where(a => postIds.Contains(a.NewsPostId) && a.Attachment.DeletedAt == null)
            .GroupBy(a => a.NewsPostId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var videos = await VideoBriefsAsync(postIds, ct);
        var people = await NewsUserTargets.LookupAsync(db, items.SelectMany(p => p.Targets).Select(t => (t.Kind, t.Value)), ct);

        var bodies = items.ToDictionary(p => p.Id, p => NewsHtml.Normalize(p.Body, p.BodyFormat));
        var summaries = items.Select(p => new NewsSummaryDto(
            p.Id, p.Type, p.Title, NormalizeStatus(p.Status), p.Author.Name, AuthorNik: "", // unused by the list; detail carries it for the avatar
            p.PublishAt, p.PublishedAt, p.IsPinned, p.PinnedAt, p.RequiresAcknowledgement,
            p.Targets.Select(t => NewsUserTargets.ToDto(t.Kind, t.Value, people)).ToList(),
            ackedIds.Contains(p.Id), p.CreatedAt, p.UpdatedAt,
            Summary: Excerpt(bodies[p.Id] is (var html, "html") ? NewsHtml.ToPlainText(html, "html") : p.Body, 160),
            IsRead: readIds.Contains(p.Id),
            IsSaved: savedIds.Contains(p.Id),
            ViewCount: views.GetValueOrDefault(p.Id),
            AttachmentCount: files.GetValueOrDefault(p.Id),
            AckDueAt: p.AckDueAt,
            EditedAt: p.EditedAt,
            Video: videos.GetValueOrDefault(p.Id),
            BodyFormat: bodies[p.Id].Format,
            ContentVersion: p.ContentVersion,
            CoverMediaId: p.CoverMediaId,
            CoverMode: p.CoverMode)).ToList();

        return new PagedResult<NewsSummaryDto>(summaries, total, page, size);
    }

    public async Task<NewsCountsDto> GetCountsAsync(Guid viewerId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var canManage = await CanManageAsync(viewerId, ct);
        var live = db.NewsPosts.AsNoTracking()
            .Where(x => x.Status == "published" && (x.PublishAt == null || x.PublishAt <= now));
        if (!canManage)
        {
            var visibleIds = await VisiblePostIdsAsync(viewerId, ct);
            live = live.Where(x => visibleIds.Contains(x.Id));
        }
        var read = db.NewsReads.Where(r => r.UserId == viewerId && r.ReadAt != null).Select(r => r.NewsPostId);
        var acked = db.NewsAcknowledgements.Where(a => a.UserId == viewerId).Select(a => a.NewsPostId);
        var saved = db.NewsBookmarks.Where(b => b.UserId == viewerId).Select(b => b.NewsPostId);

        var all = await live.CountAsync(ct);
        var unread = await live.CountAsync(x => !read.Contains(x.Id), ct);
        var needsAck = await live.CountAsync(x => x.RequiresAcknowledgement && !acked.Contains(x.Id), ct);
        var savedCount = await live.CountAsync(x => saved.Contains(x.Id), ct);
        var pinned = await live.CountAsync(x => x.IsPinned, ct);
        var scheduled = canManage
            ? await db.NewsPosts.AsNoTracking().CountAsync(x => x.Status == "published" && x.PublishAt != null && x.PublishAt > now, ct)
            : 0;
        var drafts = canManage ? await db.NewsPosts.AsNoTracking().CountAsync(x => x.Status != "published", ct) : 0;

        // Category tab counts (legacy "duka" counts as a condolence); plain GroupBy keeps the SQL portable.
        var perType = await live.GroupBy(x => x.Type).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
        var perTypeUnread = await live.Where(x => !read.Contains(x.Id)).GroupBy(x => x.Type).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
        var byType = TypeTotals(perType.Select(r => (r.Key, r.N)));
        var unreadByType = TypeTotals(perTypeUnread.Select(r => (r.Key, r.N)));
        return new NewsCountsDto(all, unread, needsAck, savedCount, pinned, scheduled, drafts, canManage, byType, unreadByType);
    }

    // ──────────────────────────────────────────────────────────────────────
    // Reader state: read / unread, bookmarks
    // ──────────────────────────────────────────────────────────────────────

    public async Task MarkReadAsync(Guid userId, Guid newsId, bool read, CancellationToken ct)
    {
        var row = await db.NewsReads.FirstOrDefaultAsync(r => r.NewsPostId == newsId && r.UserId == userId, ct);
        var now = DateTime.UtcNow;
        if (row is null)
        {
            if (!read) return;
            db.NewsReads.Add(new NewsRead { NewsPostId = newsId, UserId = userId, FirstReadAt = now, ReadAt = now });
        }
        else if (read && row.ReadAt is null) row.ReadAt = now;
        else if (!read && row.ReadAt is not null) row.ReadAt = null;
        else return;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { /* concurrent first-open from another tab: already recorded */ }
    }

    public async Task<bool> SetBookmarkAsync(Guid userId, Guid newsId, bool saved, CancellationToken ct)
    {
        var row = await db.NewsBookmarks.FirstOrDefaultAsync(b => b.NewsPostId == newsId && b.UserId == userId, ct);
        if (saved && row is null)
            db.NewsBookmarks.Add(new NewsBookmark { NewsPostId = newsId, UserId = userId, CreatedAt = DateTime.UtcNow });
        else if (!saved && row is not null)
            db.NewsBookmarks.Remove(row);
        else return saved;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { /* double click: the row already exists */ }
        return saved;
    }

    private static Dictionary<string, int> TypeTotals(IEnumerable<(string Type, int N)> rows)
    {
        var totals = new Dictionary<string, int> { ["news"] = 0, ["memo"] = 0, ["announcement"] = 0, ["condolence"] = 0 };
        foreach (var (type, n) in rows)
        {
            var key = type == "duka" ? "condolence" : type;
            totals[key] = totals.GetValueOrDefault(key) + n;
        }
        return totals;
    }
}
