using IPop.Api.Presence;
using IPop.Application.Hris;
using IPop.Core.Presence;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// Person-keyed Directory reads and writes (relations, favorites, member search). Every {key} takes the
/// user id (Guid) or, for clients not migrated yet, the NIK. Step A of item 230: the user id is the new
/// key; NIK stays in the responses until every module has moved over.
public static class DirectoryPeople
{
    public record MemberSearchRow(string Nik, string Name, string? Position, string? Department, Guid? UserId = null,
        string? Email = null, string? Site = null, string? PhotoId = null);

    /// Mail composer lookup: people by user id (preferred) and/or NIK. Together at most MemberLookupMax.
    public record MemberLookupRequest(string[]? Niks, Guid[]? UserIds = null);
    public const int MemberLookupMax = 200;

    public record Relations(DirectoryEmployee? Manager, List<DirectoryEmployee> Reports);

    /// The NIK behind a key: a Guid is looked up as the user id, anything else is taken as the NIK.
    /// Null when the Guid matches nobody (or no active user, with activeOnly).
    internal static async Task<string?> ResolveNikAsync(IPopDbContext db, string? key, bool activeOnly, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        key = key.Trim();
        if (!Guid.TryParse(key, out var id)) return key;
        return await db.Users.AsNoTracking().Where(u => u.Id == id && (!activeOnly || u.IsActive))
            .Select(u => u.Nik).FirstOrDefaultAsync(ct);
    }

    /// GET /api/directory/employees/{key}/relations: direct manager + direct reports of an active employee; null when not found.
    internal static async Task<Relations?> RelationsCore(IPopDbContext db, string key, ICalendarLeaveService? leave, CancellationToken ct)
    {
        var nik = await ResolveNikAsync(db, key, activeOnly: true, ct);
        if (nik is null) return null;
        var u = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Nik == nik && x.IsActive, ct);
        if (u is null) return null;

        var onLeave = await DirectoryEndpoints.OnLeaveAsync(db, leave, ct);
        DirectoryEmployee? manager = null;
        if (!string.IsNullOrEmpty(u.ManagerNik))
        {
            var m = await db.Users.Include(x => x.Department).Include(x => x.Site)
                .AsNoTracking().FirstOrDefaultAsync(x => x.Nik == u.ManagerNik && x.IsActive, ct);
            if (m is not null)
                manager = new DirectoryEmployee(m.Nik, m.Name, null, m.Department?.Name, m.Department?.Code,
                    m.Site?.Name, m.Site?.Code, null, m.Email, m.Extension, m.Location,
                    PresenceStatus.ComputeStatusWithLeave(m.PresenceLastSeenAt, m.PresenceManualStatus, DateTime.UtcNow, m.PresenceIsIdle,
                        onLeave.For(m.Id).OnLeave), null, m.PhotoPath, UserId: m.Id, BackOn: onLeave.For(m.Id).BackOn);
        }

        var reports = await db.Users.Include(x => x.Department).Include(x => x.Site)
            .AsNoTracking().Where(x => x.ManagerNik == u.Nik && x.IsActive)
            .OrderBy(x => x.Name)
            .Select(x => new DirectoryEmployee(x.Nik, x.Name, null, x.Department!.Name, x.Department.Code,
                x.Site!.Name, x.Site.Code, u.Name, x.Email, x.Extension, x.Location,
                PresenceStatus.ComputeStatus(x.PresenceLastSeenAt, x.PresenceManualStatus, DateTime.UtcNow, x.PresenceIsIdle),
                null, x.PhotoPath, false, null, x.Id))
            .ToListAsync(ct);
        reports = reports.Select(r => DirectoryEndpoints.WithLeave(r, onLeave) with { ManagerId = u.Id }).ToList();
        return new Relations(manager, reports);
    }

    /// GET /api/directory/favorites: the caller's favorite contacts, newest first. Default = NIKs (legacy);
    /// byId = user ids as strings (a contact whose account no longer exists is skipped).
    internal static async Task<List<string>> FavoritesCore(IPopDbContext db, string callerNik, bool byId, CancellationToken ct)
    {
        var rows = db.UserFavoriteContacts.AsNoTracking().Where(f => f.User.Nik == callerNik).OrderByDescending(f => f.CreatedAt);
        if (!byId) return await rows.Select(f => f.ContactNik).ToListAsync(ct);
        var niks = await rows.Select(f => f.ContactNik).ToListAsync(ct);
        var ids = await db.Users.AsNoTracking().Where(u => niks.Contains(u.Nik))
            .Select(u => new { u.Nik, u.Id }).ToListAsync(ct);
        var byNik = ids.GroupBy(x => x.Nik, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
        return niks.Where(byNik.ContainsKey).Select(n => byNik[n].ToString()).ToList();
    }

    /// PUT/DELETE /api/directory/favorites/{key}: (status, body). Rows are still stored by ContactNik.
    internal static async Task<(int Status, object Body)> SetFavoriteCore(IPopDbContext db, string callerNik, string key,
        bool favorite, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key) || (!Guid.TryParse(key, out _) && key.Trim().Length > 32))
            return (422, new { code = "invalid_nik", message = "Invalid contact." });
        var user = await db.Users.FirstOrDefaultAsync(u => u.Nik == callerNik, ct);
        if (user is null) return (401, new { code = "unauthorized" });
        // Removing also works for an account that has since been deactivated.
        var contactNik = await ResolveNikAsync(db, key, activeOnly: favorite, ct);
        var contactId = contactNik is null ? (Guid?)null
            : await db.Users.AsNoTracking().Where(u => u.Nik == contactNik).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);

        if (!favorite)
        {
            if (contactNik is not null)
                await db.UserFavoriteContacts.Where(f => f.UserId == user.Id && f.ContactNik == contactNik).ExecuteDeleteAsync(ct);
            return (200, new { nik = contactNik ?? key, userId = contactId, favorite = false });
        }

        if (contactNik is null) return (404, new { code = "contact_not_found", message = "Employee not found." });
        if (string.Equals(callerNik, contactNik, StringComparison.OrdinalIgnoreCase))
            return (422, new { code = "cannot_favorite_self", message = "Cannot favorite yourself." });
        // Kontak harus pegawai aktif yang ada di direktori.
        if (!await db.Users.AsNoTracking().AnyAsync(u => u.Nik == contactNik && u.IsActive, ct))
            return (404, new { code = "contact_not_found", message = "Employee not found." });

        if (!await db.UserFavoriteContacts.AnyAsync(f => f.UserId == user.Id && f.ContactNik == contactNik, ct))
        {
            db.UserFavoriteContacts.Add(new Core.Entities.UserFavoriteContact
            {
                Id = Guid.NewGuid(), UserId = user.Id, ContactNik = contactNik, CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync(ct);
        }
        return (200, new { nik = contactNik, userId = contactId, favorite = true });
    }

    /// The member-search row: Email and Site tell two people with the same name apart; position only for an admin.
    internal static IQueryable<MemberSearchRow> ProjectMembers(IQueryable<Core.Entities.User> users, bool admin) =>
        users.OrderBy(u => u.Name).Take(8).Select(u => new MemberSearchRow(u.Nik, u.Name, admin ? u.Position : null,
            u.Department != null ? u.Department.Name : null, u.Id, u.Email,
            u.SiteId != null ? (u.Site != null ? u.Site.Name : null) : (u.Division != null && u.Division.Site != null ? u.Division.Site.Name : null),
            u.PhotoPath));

    /// POST /api/directory/member-lookup: department / site / email / photo for people a form holds by key only (a Mail draft, a
    /// reply). Office rule (NIK and position are admin-only): a normal user can look people up by user id only, and the rows
    /// come back with an empty Nik and no position; only an admin may look up by NIK and gets both.
    internal static async Task<MemberSearchRow[]> LookupMembersCore(string[]? niks, Guid[]? userIds, bool admin, IPopDbContext db, CancellationToken ct)
    {
        var ids = (userIds ?? []).Distinct().Take(MemberLookupMax).ToArray();
        var wanted = !admin ? [] : (niks ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct().Take(MemberLookupMax - ids.Length).ToArray();
        if (wanted.Length + ids.Length == 0) return [];
        return await db.Users.AsNoTracking().Where(u => u.IsActive && (ids.Contains(u.Id) || wanted.Contains(u.Nik)))
            .Select(u => new MemberSearchRow(admin ? u.Nik : "", u.Name, admin ? u.Position : null,
                u.Department != null ? u.Department.Name : null, u.Id, u.Email,
                u.SiteId != null ? (u.Site != null ? u.Site.Name : null) : (u.Division != null && u.Division.Site != null ? u.Division.Site.Name : null),
                u.PhotoPath)).ToArrayAsync(ct);
    }

    /// GET /api/photos: which people have a photo. Default (legacy) = NIK keys, plus user id keys when
    /// withIdsInLegacy (admins only: one map holding both keys with the same photo id pairs every NIK with
    /// its user id, the map must not hand that to a normal user). byId = user id keys only, no NIK.
    internal static async Task<Dictionary<string, string>> PhotoMapCore(IPopDbContext db, bool byId, CancellationToken ct,
        bool withIdsInLegacy = true)
    {
        var rows = await db.Users.AsNoTracking().Where(u => u.PhotoPath != null && u.IsActive)
            .Select(u => new { u.Id, u.Nik, u.PhotoPath }).ToListAsync(ct);
        var map = byId ? [] : rows.ToDictionary(u => u.Nik, u => u.PhotoPath!);
        if (byId || withIdsInLegacy)
            foreach (var u in rows) map[u.Id.ToString()] = u.PhotoPath!;
        return map;
    }
}
