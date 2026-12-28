using IPop.Application.Mail;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Mail;

/// Replaced = official-tag create only: personal tags of the same name that the new official tag took over (switched off, kept).
public sealed record MailTagResult(bool Ok, string? Code, string? Message, MailTagDto? Tag = null, int Replaced = 0)
{
    public static MailTagResult Fail(string code, string message) => new(false, code, message);
}

/// Create/change/delete tags (personal by their owner, official by Admin) and the sidebar numbers.
/// The caller's role is checked at the endpoint (AdminOnly); this class trusts nothing about names or colours.
public sealed class MailTagManager(IPopDbContext db)
{
    public async Task<MailTagListDto> ListAsync(Guid userId, CancellationToken ct)
    {
        var official = await MailTagCatalog.OfficialAsync(db, false, ct);
        var mine = await MailTagCatalog.MineAsync(db, userId, ct);
        var known = MailSubjectTags.Index(official, mine);
        return new MailTagListDto(official, mine, await UnreadAsync(userId, known, ct));
    }

    /// Unread Inbox mails per tag (muted threads excluded, like the Inbox badge). The Inbox's unread set is small,
    /// so the subjects are read and parsed here instead of teaching SQL the tag grammar.
    public async Task<IReadOnlyDictionary<Guid, int>> UnreadAsync(Guid userId, IReadOnlyDictionary<string, MailTagDto> known, CancellationToken ct)
    {
        var counts = new Dictionary<Guid, int>();
        if (known.Count == 0) return counts;
        var subjects = await db.MailRecipients.AsNoTracking()
            .Where(r => r.UserId == userId && r.Folder == "inbox" && !r.IsRead && !r.IsMuted && EF.Functions.Like(r.Mail.Subject, "%[%]%"))
            .Select(r => r.Mail.Subject).ToListAsync(ct);
        foreach (var s in subjects)
            foreach (var t in MailSubjectTags.Parse(s, known).Tags)
                counts[t.Id] = counts.GetValueOrDefault(t.Id) + 1;
        return counts;
    }

    // ── personal tags ────────────────────────────────────────────────────────

    public async Task<MailTagResult> CreateMineAsync(Guid userId, string? name, string? color, CancellationToken ct)
    {
        if (!MailSubjectTags.TryCleanName(name, out var clean)) return BadName();
        if (MailSubjectTags.NormalizeColor(color) is not { } c) return BadColor();
        var key = MailSubjectTags.Normalize(clean);
        if (await db.MailTags.AnyAsync(t => t.OwnerUserId == null && t.NormalizedName == key, ct))
            return MailTagResult.Fail("official_name", "That name is an official tag. Use the official tag instead.");
        if (await db.MailTags.AnyAsync(t => t.OwnerUserId == userId && t.NormalizedName == key, ct)) return Duplicate();
        if (await db.MailTags.CountAsync(t => t.OwnerUserId == userId, ct) >= MailSubjectTags.MaxPersonalTags)
            return MailTagResult.Fail("too_many", $"You can have up to {MailSubjectTags.MaxPersonalTags} tags of your own.");
        var now = DateTime.UtcNow;
        var tag = new MailTag { Id = Guid.NewGuid(), OwnerUserId = userId, Name = clean, NormalizedName = key, Color = c, SortOrder = 100, IsActive = true, CreatedAt = now, UpdatedAt = now };
        db.MailTags.Add(tag);
        if (await TrySaveAsync(ct) is { } clash) { db.Entry(tag).State = EntityState.Detached; return clash; }
        return new MailTagResult(true, null, null, MailTagCatalog.ToDto(tag));
    }

    public async Task<MailTagResult> UpdateMineAsync(Guid userId, Guid id, string? name, string? color, CancellationToken ct)
    {
        var tag = await db.MailTags.FirstOrDefaultAsync(t => t.Id == id && t.OwnerUserId == userId, ct);
        if (tag is null) return NotFound();
        if (name is not null)
        {
            if (!MailSubjectTags.TryCleanName(name, out var clean)) return BadName();
            var key = MailSubjectTags.Normalize(clean);
            if (key != tag.NormalizedName)
            {
                if (await db.MailTags.AnyAsync(t => t.OwnerUserId == null && t.NormalizedName == key, ct))
                    return MailTagResult.Fail("official_name", "That name is an official tag. Use the official tag instead.");
                if (await db.MailTags.AnyAsync(t => t.OwnerUserId == userId && t.NormalizedName == key && t.Id != id, ct)) return Duplicate();
            }
            // A tag an official one had switched off works again under a name of its own.
            if (key != tag.NormalizedName) tag.IsActive = true;
            tag.Name = clean;
            tag.NormalizedName = key;
        }
        if (color is not null)
        {
            if (MailSubjectTags.NormalizeColor(color) is not { } c) return BadColor();
            tag.Color = c;
        }
        tag.UpdatedAt = DateTime.UtcNow;
        if (await TrySaveAsync(ct) is { } clash) return clash;
        return new MailTagResult(true, null, null, MailTagCatalog.ToDto(tag));
    }

    public async Task<bool> DeleteMineAsync(Guid userId, Guid id, CancellationToken ct)
        => await db.MailTags.Where(t => t.Id == id && t.OwnerUserId == userId).ExecuteDeleteAsync(ct) > 0;

    // ── official tags (Admin) ────────────────────────────────────────────────

    public async Task<IReadOnlyList<OfficialTagAdminDto>> ListOfficialAsync(CancellationToken ct)
    {
        var official = await MailTagCatalog.OfficialAsync(db, true, ct);
        var known = MailSubjectTags.Index(official, []);
        var since = DateTime.UtcNow.AddDays(-30);
        // Only sent mail from the last 30 days whose subject opens with a bracket can carry a tag.
        var subjects = await db.Mails.AsNoTracking()
            .Where(m => m.SentAt != null && m.SentAt >= since && EF.Functions.Like(m.Subject, "%[%]%"))
            .Select(m => m.Subject).ToListAsync(ct);
        var used = new Dictionary<Guid, int>();
        foreach (var s in subjects)
            foreach (var t in MailSubjectTags.Parse(s, known).Tags) used[t.Id] = used.GetValueOrDefault(t.Id) + 1;
        return official.Select(t => new OfficialTagAdminDto(t, used.GetValueOrDefault(t.Id))).ToList();
    }

    public async Task<MailTagResult> CreateOfficialAsync(string? name, string? description, string? color, CancellationToken ct)
    {
        if (!MailSubjectTags.TryCleanName(name, out var clean)) return BadName();
        if (MailSubjectTags.NormalizeColor(color) is not { } c) return BadColor();
        var desc = CleanDescription(description);
        if (desc is { Length: > 200 }) return MailTagResult.Fail("invalid_description", "The meaning can be up to 200 characters.");
        var key = MailSubjectTags.Normalize(clean);
        if (await db.MailTags.AnyAsync(t => t.OwnerUserId == null && t.NormalizedName == key, ct)) return Duplicate();
        var all = await db.MailTags.Where(t => t.OwnerUserId == null).Select(t => t.SortOrder).ToListAsync(ct);
        if (all.Count >= MailSubjectTags.MaxOfficialTags) return MailTagResult.Fail("too_many", $"There can be up to {MailSubjectTags.MaxOfficialTags} official tags.");
        var now = DateTime.UtcNow;
        var tag = new MailTag { Id = Guid.NewGuid(), Name = clean, NormalizedName = key, Color = c, Description = desc, SortOrder = (all.Count == 0 ? 0 : all.Max()) + 10, IsActive = true, CreatedAt = now, UpdatedAt = now };
        db.MailTags.Add(tag);
        // An official name wins over a personal tag of the same name (MailSubjectTags.Index), which would leave that
        // person's tag silently dead. Switch those tags off on purpose (kept, so they can rename or delete them: the
        // list shows "replaced by the official tag") and tell Admin how many people it touched.
        var shadowed = await db.MailTags.Where(t => t.OwnerUserId != null && t.NormalizedName == key && t.IsActive).ToListAsync(ct);
        foreach (var p in shadowed) { p.IsActive = false; p.UpdatedAt = now; }
        if (await TrySaveAsync(ct) is { } clash) { db.Entry(tag).State = EntityState.Detached; return clash; }
        return new MailTagResult(true, null, null, MailTagCatalog.ToDto(tag), shadowed.Count);
    }

    /// The name is fixed once created (subjects already use it); meaning, colour, order and on/off can change.
    public async Task<MailTagResult> UpdateOfficialAsync(Guid id, string? description, string? color, int? sortOrder, bool? isActive, CancellationToken ct)
    {
        var tag = await db.MailTags.FirstOrDefaultAsync(t => t.Id == id && t.OwnerUserId == null, ct);
        if (tag is null) return NotFound();
        if (description is not null)
        {
            var desc = CleanDescription(description);
            if (desc is { Length: > 200 }) return MailTagResult.Fail("invalid_description", "The meaning can be up to 200 characters.");
            tag.Description = desc;
        }
        if (color is not null)
        {
            if (MailSubjectTags.NormalizeColor(color) is not { } c) return BadColor();
            tag.Color = c;
        }
        if (sortOrder is { } so) tag.SortOrder = Math.Clamp(so, 0, 10_000);
        if (isActive is { } on) tag.IsActive = on;
        tag.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return new MailTagResult(true, null, null, MailTagCatalog.ToDto(tag));
    }

    /// Two people saving the same name at once both pass the "already exists" check; the unique index lets one win.
    /// The loser gets the same 422 "already exists" instead of a 500.
    private async Task<MailTagResult?> TrySaveAsync(CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); return null; }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex)) { return Duplicate(); }
    }

    private static bool IsUniqueViolation(DbUpdateException ex)
    {
        for (var e = ex.InnerException; e is not null; e = e.InnerException)
        {
            if (e is Npgsql.PostgresException { SqlState: "23505" }) return true;
            if (e.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase)) return true;   // SQLite (tests)
        }
        return false;
    }

    private static string? CleanDescription(string? d) => string.IsNullOrWhiteSpace(d) ? null : d.Trim();
    private static MailTagResult BadName() => MailTagResult.Fail("invalid_name", $"Use 1–{MailSubjectTags.MaxNameLength} letters, numbers, spaces or dashes.");
    private static MailTagResult BadColor() => MailTagResult.Fail("invalid_color", "Pick one of the colours in the list.");
    private static MailTagResult Duplicate() => MailTagResult.Fail("duplicate", "A tag with this name already exists.");
    private static MailTagResult NotFound() => MailTagResult.Fail("not_found", "Tag not found.");
}
