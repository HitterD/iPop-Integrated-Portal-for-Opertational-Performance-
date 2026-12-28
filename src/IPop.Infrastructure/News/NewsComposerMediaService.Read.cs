using IPop.Application.Files;
using IPop.Application.News;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.News;

// Authorized reads of composer media (split out of NewsComposerMediaService.cs).
public sealed partial class NewsComposerMediaService
{
    // ──────────────────────────────────────────────────────────────────────
    // Authorized read + ticket re-check
    // ──────────────────────────────────────────────────────────────────────

    public async Task<NewsComposerMediaResult?> GetForDraftAsync(Guid actorId, Guid draftId, Guid mediaId, CancellationToken ct)
    {
        if (!await IsActiveUserAsync(actorId, ct)) return null;
        var draft = await db.NewsComposerDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.Id == draftId, ct);
        if (draft is null || draft.OwnerId != actorId) return null;
        if (await AuthorizeDraftAsync(draft, actorId, ct) is not null) return null;
        if (!await DraftCanReadMediaAsync(draft, mediaId, ct)) return null;

        var media = await db.NewsComposerMedia.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == mediaId && m.DeletedAt == null, ct);
        return media is null ? null : Ok(media, ContextDraft, draftId);
    }

    public async Task<IReadOnlyList<NewsComposerMediaDto>?> ListDraftMediaAsync(Guid actorId, Guid draftId, CancellationToken ct)
    {
        if (!await IsActiveUserAsync(actorId, ct)) return null;
        var draft = await db.NewsComposerDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.Id == draftId, ct);
        if (draft is null || draft.OwnerId != actorId) return null;
        if (await AuthorizeDraftAsync(draft, actorId, ct) is not null) return null;

        var referenced = db.NewsComposerDraftMedia.AsNoTracking()
            .Where(r => r.DraftId == draftId).Select(r => r.MediaId);
        // Uploaded-but-not-yet-saved assets: scoped to this exact draft through UploadDraftId, which
        // the upload sets and the CAS autosave never touches. This is what keeps media the editor is
        // still showing alive across the first autosave, without an upload writing content ref rows.
        var rows = await db.NewsComposerMedia.AsNoTracking()
            .Where(m => m.DeletedAt == null && (referenced.Contains(m.Id) || m.UploadDraftId == draftId))
            .OrderBy(m => m.CreatedAt)
            .ToListAsync(ct);
        return rows.Select(m => Dto(m, ContextDraft, draftId)).ToList();
    }

    public async Task<IReadOnlyList<NewsComposerMediaDto>?> ListPostMediaAsync(Guid actorId, Guid postId, CancellationToken ct)
    {
        if (!await IsActiveUserAsync(actorId, ct)) return null;
        // NewsService owns post visibility (status, schedule, targeting, author/manager override).
        if (!await news.CanViewAsync(actorId, postId, ct)) return null;

        var rows = await db.NewsPostMedia.AsNoTracking()
            .Where(r => r.NewsPostId == postId)
            .Join(db.NewsComposerMedia.AsNoTracking().Where(m => m.DeletedAt == null),
                r => r.MediaId, m => m.Id, (r, m) => m)
            .OrderBy(m => m.CreatedAt)
            .ToListAsync(ct);
        return rows.Select(m => Dto(m, ContextPost, postId)).ToList();
    }

    public async Task<NewsComposerMediaFile?> OpenAsync(
        Guid mediaId, Guid userId, string contextKind, Guid contextId, bool poster, CancellationToken ct)
    {
        var media = await ReadableAsync(mediaId, userId, contextKind, contextId, ct);
        if (media is null) return null;
        if (poster && media.Kind != KindVideo) return null;

        return media.Kind switch
        {
            KindVideo => await OpenVideoAsync(media, poster, ct),
            KindFile when media.AttachmentId is { } aid => await OpenStoredAsync(aid, ct),
            _ => media.AttachmentId is { } imageId ? await OpenStoredAsync(imageId, ct) : null,
        };
    }

    public async Task<string?> ReadableImageTypeAsync(Guid mediaId, Guid userId, string contextKind, Guid contextId, CancellationToken ct) =>
        await ReadableAsync(mediaId, userId, contextKind, contextId, ct) is { Kind: KindImage } media ? media.ContentType : null;

    /// The live asset, or null when it is gone or this user may not read it (any more) through this context.
    private async Task<NewsComposerMedia?> ReadableAsync(Guid mediaId, Guid userId, string contextKind, Guid contextId, CancellationToken ct)
    {
        // Re-check the user first: a deactivated account loses access even with a valid ticket.
        if (!await IsActiveUserAsync(userId, ct)) return null;

        var media = await db.NewsComposerMedia.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == mediaId && m.DeletedAt == null, ct);
        // The ticket names a context; access is decided by the *current* reference graph, so an
        // audience change, a discarded draft or a re-linked asset closes the door immediately.
        return media is not null && await ContextCanReadAsync(media, userId, contextKind, contextId, ct) ? media : null;
    }

    private async Task<NewsComposerMediaFile?> OpenStoredAsync(Guid attachmentId, CancellationToken ct)
    {
        try
        {
            var opened = await store.OpenAsync(attachmentId, ct);
            return opened is null ? null : new NewsComposerMediaFile(null, opened.Value.Content, opened.Value.Meta.ContentType, opened.Value.Meta.FileName);
        }
        catch (SynoException ex)
        {
            log?.LogWarning(ex, "Opening stored composer attachment {Id} failed.", attachmentId);
            return null;
        }
    }

    private async Task<NewsComposerMediaFile?> OpenVideoAsync(NewsComposerMedia media, bool poster, CancellationToken ct)
    {
        if (poster)
        {
            if (media.ThumbnailPath is null) return null;
            var pf = SafeFull(media.ThumbnailPath);
            if (pf is null || !File.Exists(pf)) return null;
            return new NewsComposerMediaFile(pf, null, PosterContentType(pf), Path.GetFileName(pf));
        }
        if (media.LocalPath is null) return null;
        var full = SafeFull(media.LocalPath);
        if (full is null) return null;
        if (!File.Exists(full) && !await RestoreFromNasAsync(media, full, ct)) return null;
        return new NewsComposerMediaFile(full, null, media.ContentType, media.FileName);
    }

    /// The ticket's context no longer authorizes this asset: a draft must still be an editable
    /// context for that media and still reference it (or be its unpromoted owner), and a post must
    /// still be visible *and* still reference it (or be its promoted home).
    private async Task<bool> ContextCanReadAsync(NewsComposerMedia media, Guid userId, string contextKind, Guid contextId, CancellationToken ct)
    {
        if (contextKind == ContextDraft)
        {
            var draft = await db.NewsComposerDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.Id == contextId, ct);
            if (draft is null || draft.OwnerId != userId) return false;
            if (await AuthorizeDraftAsync(draft, userId, ct) is not null) return false;
            if (await DraftCanReadMediaAsync(draft, media.Id, ct)) return true;
            // The original upload stays readable through its own draft scope until promotion.
            return media.UploadDraftId == draft.Id;
        }

        if (contextKind == ContextPost)
        {
            if (!await news.CanViewAsync(userId, contextId, ct)) return false;
            if (await db.NewsPostMedia.AsNoTracking().AnyAsync(r => r.NewsPostId == contextId && r.MediaId == media.Id, ct))
                return true;
            // Promotion writes the post rows; the author's ticket keeps working in the same window.
            return media.OwnerId == userId;
        }

        return false;
    }

    /// The draft editor's read union: rows the autosave wrote, plus the assets uploaded into *this*
    /// draft that no autosave has referenced yet. Never another draft's uploads.
    private async Task<bool> DraftCanReadMediaAsync(NewsComposerDraft draft, Guid mediaId, CancellationToken ct)
    {
        if (await db.NewsComposerDraftMedia.AsNoTracking()
                .AnyAsync(r => r.DraftId == draft.Id && r.MediaId == mediaId, ct)) return true;
        return await db.NewsComposerMedia.AsNoTracking()
            .AnyAsync(m => m.Id == mediaId && m.DeletedAt == null && m.UploadDraftId == draft.Id, ct);
    }
}
