using IPop.Application.Mail;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Mail;

/// Reads the tags a user can see: the official ones (everyone) plus their own. Never another user's tags.
public static class MailTagCatalog
{
    public static MailTagDto ToDto(MailTag t) => new(t.Id, t.Name, t.Color, t.Description, t.OwnerUserId is null, t.SortOrder, t.IsActive);

    public static async Task<List<MailTagDto>> OfficialAsync(IPopDbContext db, bool includeInactive, CancellationToken ct)
    {
        var q = db.MailTags.AsNoTracking().Where(t => t.OwnerUserId == null);
        if (!includeInactive) q = q.Where(t => t.IsActive);
        return (await q.OrderBy(t => t.SortOrder).ThenBy(t => t.Name).ToListAsync(ct)).Select(ToDto).ToList();
    }

    public static async Task<List<MailTagDto>> MineAsync(IPopDbContext db, Guid userId, CancellationToken ct)
        => (await db.MailTags.AsNoTracking().Where(t => t.OwnerUserId == userId)
                .OrderBy(t => t.SortOrder).ThenBy(t => t.Name).ToListAsync(ct)).Select(ToDto).ToList();

    /// The official tags picked for a mail that are still switched on, strongest first. This (not the subject text) is what
    /// notifications should act on: the first one decides.
    public static async Task<List<MailTagDto>> OfficialOnMailAsync(IPopDbContext db, Guid mailId, CancellationToken ct)
        => MailOfficialTags.StrongestFirst((await db.MailOfficialTags.AsNoTracking()
                .Where(x => x.MailId == mailId && x.Tag.IsActive).Select(x => x.Tag).ToListAsync(ct)).Select(ToDto)).ToList();

    /// Active official + the user's own, keyed by normalised name (official wins a name clash).
    public static async Task<IReadOnlyDictionary<string, MailTagDto>> KnownAsync(IPopDbContext db, Guid userId, CancellationToken ct)
        => MailSubjectTags.Index(await OfficialAsync(db, false, ct), await MineAsync(db, userId, ct));
}
