using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using IPop.Api.Presence;
using IPop.Application.Hris;
using IPop.Application.Rbac;
using IPop.Core.Presence;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Search;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// Person-keyed Directory reads and writes (relations, favorites, member search). Every {key} takes the
/// user id (Guid) or, for clients not migrated yet, the NIK. Step A of item 230: the user id is the new
/// key. Step C (item 230): NIK, manager NIK and position go to an Admin only (owner 2026-12-17); the Approval & Org
/// pickers also show the NIK to HC staff holding approval.manage or directory.manage (owner 2026-12-18).
public static class DirectoryPeople
{
    /// The caller's user id: the token's sub, else the account behind its nik claim.
    internal static async Task<Guid?> CallerIdAsync(HttpContext http, IPopDbContext db, CancellationToken ct)
    {
        var sub = http.User.FindFirstValue(JwtRegisteredClaimNames.Sub) ?? http.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (Guid.TryParse(sub, out var id)) return id;
        var nik = http.User.FindFirstValue("nik");
        if (string.IsNullOrEmpty(nik)) return null;
        return await db.Users.AsNoTracking().Where(u => u.Nik == nik).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
    }

    /// True for an Admin (DB role, PeopleViewer): the only caller who gets NIK, manager NIK and position in Directory reads.
    internal static async Task<bool> CanSeeNikAsync(HttpContext http, IPopDbContext db, CancellationToken ct)
        => await CallerIdAsync(http, db, ct) is { } id && await PeopleViewer.CanSeeNikAsync(db, id, ct);

    /// The Approval & Org pickers (member-search with full=true): an Admin, or HC staff with approval.manage or
    /// directory.manage. Checked here from the database, never from a client flag; position stays Admin-only.
    internal static async Task<(bool Nik, bool Position)> OrgPickerViewerAsync(HttpContext http, IPopDbContext db,
        IPermissionEvaluator perms, CancellationToken ct)
    {
        if (await CallerIdAsync(http, db, ct) is not { } id) return (false, false);
        if (await PeopleViewer.CanSeeNikAsync(db, id, ct)) return (true, true);
        var hc = await perms.IsAllowedAsync(id, "approval.manage", null, ct)
              || await perms.IsAllowedAsync(id, "directory.manage", null, ct);
        return (hc, false);
    }

    /// A Directory row as a non-admin may receive it: no NIK (empty, the field is not nullable), no manager NIK, no position.
    /// The user id and manager id stay: every client keys people by them.
    public static DirectoryEmployee ForViewer(DirectoryEmployee e, bool admin)
        => admin ? e : e with { Nik = "", ManagerNik = null, Position = null };

    public record MemberSearchRow(string Nik, string Name, string? Position, string? Department, Guid? UserId = null,
        string? Email = null, string? Site = null, string? PhotoId = null);

    /// Mail composer lookup: people by user id (preferred) and/or NIK. Together at most MemberLookupMax.
    public record MemberLookupRequest(string[]? Niks, Guid[]? UserIds = null);
    public const int MemberLookupMax = 200;

    public record Relations(DirectoryEmployee? Manager, List<DirectoryEmployee> Reports);

    /// The NIK behind a key: a Guid is looked up as the user id, anything else is taken as the NIK.
    /// Null when the Guid matches nobody (or no active user, with activeOnly).
    /// <paramref name="admin"/> and <paramref name="callerNik"/> are required (item 277, fail-closed: a new caller has to say
    /// who it serves). For a non-admin a key that is not a Guid only counts when it is the caller's own NIK, anything else is
    /// "not found", so a NIK guessed by a normal user tells them nothing (no NIK oracle on relations, ?manager= or favorites).
    internal static async Task<string?> ResolveNikAsync(IPopDbContext db, string? key, bool activeOnly, bool admin, string? callerNik,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        key = key.Trim();
        if (!Guid.TryParse(key, out var id))
            return admin || string.Equals(key, callerNik, StringComparison.OrdinalIgnoreCase) ? key : null;
        return await db.Users.AsNoTracking().Where(u => u.Id == id && (!activeOnly || u.IsActive))
            .Select(u => u.Nik).FirstOrDefaultAsync(ct);
    }

    /// GET /api/directory/employees/{key}/relations: direct manager + direct reports of an active employee; null when not found.
    internal static async Task<Relations?> RelationsCore(IPopDbContext db, string key, ICalendarLeaveService? leave, bool admin,
        string? callerNik, CancellationToken ct)
    {
        var nik = await ResolveNikAsync(db, key, activeOnly: true, admin, callerNik, ct);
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
        reports = reports.Where(r => IPop.Application.DirectoryAccounts.IsPerson(r.Name))
            .Select(r => DirectoryEndpoints.WithLeave(r, onLeave) with { ManagerId = u.Id }).ToList();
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
    /// The answer names the contact's NIK to an Admin only; a non-admin addresses people by user id (or their own NIK),
    /// and any other key is "contact_not_found" for both verbs, whatever its format (no NIK oracle, item 230 step C2).
    internal static async Task<(int Status, object Body)> SetFavoriteCore(IPopDbContext db, string callerNik, string key,
        bool favorite, bool admin, CancellationToken ct)
    {
        var notFound = (404, (object)new { code = "contact_not_found", message = "Employee not found." });
        var isGuid = Guid.TryParse(key, out _);
        if (!admin && !isGuid && !string.Equals(key?.Trim(), callerNik, StringComparison.OrdinalIgnoreCase)) return notFound;
        if (string.IsNullOrWhiteSpace(key) || (!isGuid && key.Trim().Length > 32))
            return (422, new { code = "invalid_nik", message = "Invalid contact." });
        var user = await db.Users.FirstOrDefaultAsync(u => u.Nik == callerNik, ct);
        if (user is null) return (401, new { code = "unauthorized" });
        // Removing also works for an account that has since been deactivated.
        var contactNik = await ResolveNikAsync(db, key, activeOnly: favorite, admin, callerNik, ct);
        var contactId = contactNik is null ? (Guid?)null
            : await db.Users.AsNoTracking().Where(u => u.Nik == contactNik).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);

        if (!favorite)
        {
            if (contactNik is not null)
                await db.UserFavoriteContacts.Where(f => f.UserId == user.Id && f.ContactNik == contactNik).ExecuteDeleteAsync(ct);
            return (200, new { nik = admin ? contactNik ?? key : null, userId = contactId, favorite = false });
        }

        if (contactNik is null) return notFound;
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
        return (200, new { nik = admin ? contactNik : null, userId = contactId, favorite = true });
    }

    /// The member-search row: Email and Site tell two people with the same name apart; NIK only when <paramref name="nik"/>
    /// (Admin, or HC in the Approval & Org pickers), position only for an admin.
    internal static IQueryable<MemberSearchRow> ProjectMembers(IQueryable<Core.Entities.User> users, bool admin, bool? nik = null)
    {
        var showNik = nik ?? admin;
        return users.OrderBy(u => u.Name).Take(8).Select(u => new MemberSearchRow(showNik ? u.Nik : "", u.Name, admin ? u.Position : null,
            u.Department != null ? u.Department.Name : null, u.Id, u.Email,
            u.SiteId != null ? (u.Site != null ? u.Site.Name : null) : (u.Division != null && u.Division.Site != null ? u.Division.Site.Name : null),
            u.PhotoPath));
    }

    /// GET /api/directory/member-search. NIK and position are admin-only (office policy). Only the /admin pickers ask for
    /// full=true: there an Admin gets both, and HC staff with approval.manage or directory.manage get the NIK (Approval and
    /// Org, owner 2026-12-18), all checked on the server. Without full an Admin still gets the NIK (no position); everyone
    /// else matches on name only and gets neither. <paramref name="match"/> replaces the ILIKE filter in SQLite tests.
    internal static async Task<List<MemberSearchRow>> MemberSearchCore(string? q, bool? full, HttpContext http, IPopDbContext db,
        IPermissionEvaluator perms, CancellationToken ct,
        Func<IQueryable<Core.Entities.User>, string, bool, IQueryable<Core.Entities.User>>? match = null)
    {
        if (string.IsNullOrWhiteSpace(q) || q.Trim().Length < 2) return [];
        var (nik, position) = full == true ? await OrgPickerViewerAsync(http, db, perms, ct) : (await CanSeeNikAsync(http, db, ct), false);
        var users = db.Users.AsNoTracking().Where(u => u.IsActive);
        users = match is not null ? match(users, q, nik) : IlikeNameOrNik(users, DirectoryEndpoints.LikePattern(q), nik);
        return await ProjectMembers(users, position, nik).ToListAsync(ct);
    }

    private static IQueryable<Core.Entities.User> IlikeNameOrNik(IQueryable<Core.Entities.User> users, string pat, bool nik) =>
        users.Where(u => EF.Functions.ILike(u.Name, pat, @"\") || (nik && EF.Functions.ILike(u.Nik, pat, @"\")));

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

    /// GET /api/photos: which people have a photo, as user id → photo id. Only an Admin's default map (not byId) also holds
    /// the NIK keys: one map with both keys and the same photo id would pair every NIK with its user id, so a normal user
    /// never gets it (item 277). <paramref name="admin"/> has no default: a new caller must say who it serves.
    internal static async Task<Dictionary<string, string>> PhotoMapCore(IPopDbContext db, bool byId, bool admin, CancellationToken ct)
    {
        var rows = await db.Users.AsNoTracking().Where(u => u.PhotoPath != null && u.IsActive)
            .Select(u => new { u.Id, u.Nik, u.PhotoPath }).ToListAsync(ct);
        var map = byId || !admin ? [] : rows.ToDictionary(u => u.Nik, u => u.PhotoPath!);
        foreach (var u in rows) map[u.Id.ToString()] = u.PhotoPath!;
        return map;
    }
}
