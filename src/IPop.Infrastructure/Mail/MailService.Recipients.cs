using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Mail;

/// Recipients are addressed by user id (a Guid string) or, for older clients and drafts, by NIK.
/// Users never need to know each other's NIK to write a mail (office rule: NIK is admin-only).
public sealed partial class MailService
{
    /// Active users for the given keys, indexed by the key as it was written (a Guid in any format, or a NIK).
    internal static async Task<Dictionary<string, User>> ResolveUsersAsync(
        IPopDbContext db, IEnumerable<string> keys, bool activeOnly, CancellationToken ct)
    {
        var distinct = keys.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).Distinct().ToList();
        var result = new Dictionary<string, User>();
        if (distinct.Count == 0) return result;

        var ids = distinct.Select(k => Guid.TryParse(k, out var g) ? g : (Guid?)null).Where(g => g is not null).Select(g => g!.Value).ToList();
        var niks = distinct.Where(k => !Guid.TryParse(k, out _)).ToList();
        var query = db.Users.AsNoTracking().Where(u => !activeOnly || u.IsActive);
        var found = await query.Where(u => ids.Contains(u.Id) || niks.Contains(u.Nik)).ToListAsync(ct);
        var byId = found.ToDictionary(u => u.Id);
        var byNik = found.GroupBy(u => u.Nik).ToDictionary(g => g.Key, g => g.First());
        foreach (var k in distinct)
        {
            if (Guid.TryParse(k, out var id)) { if (byId.TryGetValue(id, out var u)) result[k] = u; }
            else if (byNik.TryGetValue(k, out var u)) result[k] = u;
        }
        return result;
    }
}
