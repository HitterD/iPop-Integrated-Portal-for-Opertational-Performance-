using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Notes;

/// What Notes notifications do when a person loses a page or a comment goes away (owner decision 2026-12-23).
public sealed partial class NoteService
{
    public const string NotificationClient = "notes";

    /// Everything a comment notified about is published with this key + "-" + the recipient, so deleting the comment finds it.
    public static string CommentKey(Guid commentId) => $"comment-{commentId:N}";

    /// Everyone the page is open to through ownership, a share or a chat room, on the page or above it. Trash is ignored on
    /// purpose: a trashed page can come back, so it takes nobody's access away.
    private async Task<HashSet<Guid>> GrantedAsync(Guid pageId, CancellationToken ct)
    {
        var chain = await ChainAsync(pageId, ct);
        var ids = chain.Select(n => n.Id).ToList();
        var users = chain.Select(n => n.OwnerId).ToHashSet();
        var shares = await db.NoteShares.AsNoTracking().Where(s => ids.Contains(s.PageId)).Select(s => new { s.UserId, s.RoomId }).ToListAsync(ct);
        users.UnionWith(shares.Where(s => s.UserId != null).Select(s => s.UserId!.Value));
        var rooms = shares.Where(s => s.RoomId != null).Select(s => s.RoomId!.Value).ToList();
        if (rooms.Count > 0)
            users.UnionWith(await db.ChatRoomMembers.AsNoTracking().Where(m => rooms.Contains(m.RoomId) && m.LeftAt == null).Select(m => m.UserId).ToListAsync(ct));
        return users;
    }

    /// Runs a change that may take the page away from people, and removes their notifications about it and its sub-pages in the
    /// same transaction. Somebody who can still open one of those pages another way keeps the notifications of that page.
    private async Task ClearingLostAccessAsync(IReadOnlyCollection<Guid> pageIds, Func<Task> change, CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var before = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var id in pageIds) before[id] = await GrantedAsync(id, ct);
        await change();
        var removed = 0;
        foreach (var (id, had) in before)
        {
            var lost = had.Except(await GrantedAsync(id, ct)).ToList();
            if (lost.Count > 0) removed += await StageLostAsync(await SubtreeAsync(id, q => q, ct), lost, ct);
        }
        if (removed > 0) await TargetNotifications.SaveSkippingDeletedAsync(db, ct);
        if (tx is not null) await tx.CommitAsync(ct);
    }

    private async Task<int> StageLostAsync(List<Guid> pages, List<Guid> people, CancellationToken ct)
    {
        var byLink = pages.ToDictionary(p => $"/notes/{p}");
        var links = byLink.Keys.ToList();
        var rows = await db.NotificationDeliveries.AsNoTracking()
            .Where(d => people.Contains(d.UserId) && d.Request.EventType.StartsWith("note.") && links.Contains(d.Request.TargetUrl!))
            .Select(d => new { d.UserId, Link = d.Request.TargetUrl! }).Distinct().ToListAsync(ct);
        var removed = 0;
        foreach (var page in rows.GroupBy(r => r.Link))
        {
            var granted = await GrantedAsync(byLink[page.Key], ct);
            foreach (var r in page.Where(r => !granted.Contains(r.UserId)))
                removed += await TargetNotifications.StageRemoveForUserAsync(db, r.UserId, "note.", r.Link, ct);
        }
        return removed;
    }

    /// Pages deleted for good take their comments with them; the comments' notifications say so. The caller saves.
    private async Task<int> StageCommentsPurgedAsync(List<Guid> pages, CancellationToken ct)
    {
        var links = pages.Select(p => $"/notes/{p}").ToList();
        var rows = await db.NotificationRequests.Include(r => r.Deliveries)
            .Where(r => r.Client.ClientId == NotificationClient && r.IdempotencyKey.StartsWith(NotificationClient + "-comment-") && links.Contains(r.TargetUrl!))
            .ToListAsync(ct);
        NotificationCleanup.StageDeletedText(rows);
        foreach (var r in rows.Where(r => r.CreatedAt > DateTime.UtcNow - NotificationCleanup.ToastLife))
            NotificationCleanup.StageClose(db, r.Deliveries.Select(d => d.UserId).ToList(), $"notif:{r.Id:N}", r.Id);
        return rows.Count;
    }

    public async Task RecheckNotificationsAsync(Guid pageId, IReadOnlyCollection<Guid> recipients, Guid? commentId, CancellationToken ct)
    {
        try
        {
            var staged = 0;
            foreach (var user in recipients.Except(await GrantedAsync(pageId, ct)).ToList())
                staged += await TargetNotifications.StageRemoveForUserAsync(db, user, "note.", $"/notes/{pageId}", ct);
            if (commentId is { } id && !await db.NoteComments.AnyAsync(c => c.Id == id, ct))
                staged += (await NotificationCleanup.StageMessageDeletedAsync(db, NotificationClient, CommentKey(id), ct)).Count;
            if (staged > 0) await TargetNotifications.SaveSkippingDeletedAsync(db, ct);
            if ((await ChainAsync(pageId, ct)).Any(n => n.DeletedAt != null)) await ResolveClosedAsync(pageId, [pageId]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The notification itself went out; a failed re-check must not fail the comment, share or reminder it belongs to.
            TargetNotifications.ForgetUnsaved(db);
            log?.LogWarning("Notes: re-checking notifications of page {Page} failed: {Error}", pageId, ChatLogText.Failure(ex));
        }
    }

    /// The pages shared to a chat room. Read it before deleting the room: its shares go with it. Never throws, so it cannot stop the delete.
    public static async Task<List<Guid>> RoomPagesAsync(IPopDbContext db, Guid roomId, ILogger? log)
    {
        try { return await db.NoteShares.AsNoTracking().Where(s => s.RoomId == roomId).Select(s => s.PageId).Distinct().ToListAsync(CancellationToken.None); }
        catch (Exception ex)
        {
            log?.LogWarning("Notes: reading the notes shared to room {Room} failed: {Error}", roomId, ChatLogText.Failure(ex));
            return [];
        }
    }

    /// Call after these people left the room, or the room was deleted, and that is saved: removes their notifications about its notes
    /// and the sub-pages, unless they can still open the page another way. Never throws, so it cannot undo or fail the leaving.
    public static async Task ClearRoomNotificationsAsync(IPopDbContext db, Guid roomId, IReadOnlyCollection<Guid> people, ILogger? log,
        IReadOnlyCollection<Guid>? roomPages = null)
    {
        try
        {
            // Not with the caller's token: they already left, so a closed tab must not leave the text behind.
            var ct = CancellationToken.None;
            var notes = new NoteService(db);
            var pages = new HashSet<Guid>();
            foreach (var id in roomPages ?? await RoomPagesAsync(db, roomId, log))
                if (!pages.Contains(id)) pages.UnionWith(await notes.SubtreeAsync(id, q => q, ct));
            if (pages.Count > 0 && await notes.StageLostAsync(pages.ToList(), people.ToList(), ct) > 0)
                await TargetNotifications.SaveSkippingDeletedAsync(db, ct);
        }
        catch (Exception ex)
        {
            TargetNotifications.ForgetUnsaved(db);
            log?.LogWarning("Notes: clearing notifications after leaving room {Room} failed: {Error}", roomId, ChatLogText.Failure(ex));
        }
    }
}
