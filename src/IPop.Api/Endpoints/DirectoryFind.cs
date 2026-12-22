using IPop.Application;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// The Directory's own reads behind /api/directory/employees: which accounts to leave out and who a search finds.
internal static class DirectoryFind
{
    /// Active accounts that are not a person (DirectoryAccounts). Read from the names only; nothing is changed.
    internal static async Task<List<Guid>> NonPersonIdsAsync(IPopDbContext db, CancellationToken ct)
        => (await db.Users.AsNoTracking().Where(u => u.IsActive).Select(u => new { u.Id, u.Name }).ToListAsync(ct))
            .Where(u => !DirectoryAccounts.IsPerson(u.Name)).Select(u => u.Id).ToList();

    /// People in <paramref name="users"/> who match the query, with their rank. NIK and position are only searched for
    /// an Admin, so a normal user cannot find (or confirm) either one by typing it.
    internal static async Task<(Dictionary<Guid, double> Scores, bool Fuzzy)> SearchAsync(IQueryable<User> users, string q,
        bool admin, CancellationToken ct)
    {
        var rows = await users.Select(u => new
        {
            u.Id, u.Name, u.Extension, u.Email,
            Department = u.Department != null ? u.Department.Name
                : u.Division != null && u.Division.Department != null ? u.Division.Department.Name : null,
            Section = u.Division != null ? u.Division.Name : null,
            Site = u.SiteId != null ? (u.Site != null ? u.Site.Name : null)
                : (u.Division != null && u.Division.Site != null ? u.Division.Site.Name : null),
            Nik = admin ? u.Nik : null,
            Position = admin ? u.Position : null,
        }).ToListAsync(ct);
        var (hits, fuzzy) = DirectoryMatch.Find(rows, u => DirectoryMatch.Facts.Of(u.Name, u.Extension, u.Department,
            u.Section, u.Site, u.Email, u.Nik, u.Position), q);
        return (hits.ToDictionary(h => h.Item.Id, h => h.Score), fuzzy);
    }
}
