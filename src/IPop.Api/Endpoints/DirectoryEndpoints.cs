using IPop.Api.Diagnostics;
using IPop.Api.Presence;
using IPop.Api.Rbac;
using IPop.Application;
using IPop.Application.Hris;
using IPop.Application.Search;
using IPop.Core.Presence;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Search;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace IPop.Api.Endpoints;

public static class DirectoryEndpoints
{
    public static IEndpointRouteBuilder MapDirectory(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/directory/departments", async (IPopDbContext db, CancellationToken ct) =>
        {
            var depts = await db.Departments.Include(d => d.Parent).AsNoTracking()
                .Where(d => d.IsActive).ToListAsync(ct);
            var counts = await db.Users.Where(u => u.IsActive && u.DepartmentId != null)
                .GroupBy(u => u.DepartmentId!.Value)
                .Select(g => new { Id = g.Key, N = g.Count() }).ToListAsync(ct);
            var byId = counts.ToDictionary(c => c.Id, c => c.N);
            return depts.Select(d => new DirectoryDepartment(
                d.Code, d.Name, d.Parent?.Code, byId.GetValueOrDefault(d.Id)));
        }).RequireAuthorization().RequirePermission("directory.read");

        app.MapGet("/api/directory/sites", async (IPopDbContext db, CancellationToken ct) =>
            await db.Sites.AsNoTracking().Where(s => s.IsActive)
                .OrderBy(s => s.Name).Select(s => new DirectorySite(s.Code, s.Name)).ToListAsync(ct))
            .RequireAuthorization().RequirePermission("directory.read");

        app.MapGet("/api/directory/me", async (IPopDbContext db, HttpContext http, ICalendarLeaveService leave, CancellationToken ct) =>
        {
            var nik = http.User.FindFirst("nik")?.Value;
            var me = await db.Users.Include(u => u.Department).Include(u => u.Site).Include(u => u.Division)
                .Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
                .AsNoTracking().FirstOrDefaultAsync(u => u.Nik == nik, ct);
            var (meOnLeave, meBackOn) = me is null ? (false, null) : (await leave.GetEveryoneOnLeaveAsync(ct)).For(me.Id);
            return me is null
                ? Results.NotFound()
                : Results.Ok(new DirectoryEmployee(me.Nik, me.Name, null, me.Department?.Name,
                    me.Department?.Code, me.Site?.Name, me.Site?.Code, null, me.Email, me.Extension,
                    me.Location, PresenceStatus.ComputeStatusWithLeave(me.PresenceLastSeenAt,
                        me.PresenceManualStatus, DateTime.UtcNow, me.PresenceIsIdle, meOnLeave),
                    me.UserRoles.Select(ur => ur.Role.Name).ToArray(), me.PhotoPath, UserId: me.Id, BackOn: meBackOn,
                    DivisionCode: me.Division?.Code));
        }).RequireAuthorization();

        // GET /api/me/permissions — permission codes the signed-in user holds, so the client can show
        // the right Administration sections. Every endpoint still checks its own permission.
        app.MapGet("/api/me/permissions", async (IPopDbContext db, HttpContext http,
            IPop.Application.Rbac.IPermissionEvaluator perms, CancellationToken ct) =>
        {
            var nik = http.User.FindFirst("nik")?.Value;
            var id = await db.Users.AsNoTracking().Where(u => u.Nik == nik).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
            return id is null ? Results.Unauthorized() : Results.Ok(await perms.AllowedCodesAsync(id.Value, ct));
        }).RequireAuthorization();

        // ── Kontak favorit — privat per pengguna ──

        // GET /api/directory/favorites → favorite contacts of the caller: user ids with ?by=id. The legacy NIK list is for an
        // Admin only (item 230 step C); everyone else gets the user ids from either form.
        app.MapGet("/api/directory/favorites", async (string? by, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var nik = http.User.FindFirst("nik")?.Value;
            if (string.IsNullOrEmpty(nik)) return Results.Unauthorized();
            var byId = ById(by) || !await DirectoryPeople.CanSeeNikAsync(http, db, ct);
            return Results.Ok(await DirectoryPeople.FavoritesCore(db, nik, byId, ct));
        }).RequireAuthorization().RequirePermission("directory.read");

        // PUT /api/directory/favorites/{key} — favoritkan (idempotent); key = user id or NIK.
        app.MapPut("/api/directory/favorites/{key}", (string key, HttpContext http, IPopDbContext db, CancellationToken ct) =>
            SetFavoriteAsync(key, true, http, db, ct)).RequireAuthorization().RequirePermission("directory.read");

        // DELETE /api/directory/favorites/{key} — lepas favorit (idempotent: 200 meski belum ada); key = user id or NIK.
        app.MapDelete("/api/directory/favorites/{key}", (string key, HttpContext http, IPopDbContext db, CancellationToken ct) =>
            SetFavoriteAsync(key, false, http, db, ct)).RequireAuthorization().RequirePermission("directory.read");

        // GET /api/directory/employees/{key}/relations — atasan langsung + bawahan langsung; key = user id or NIK.
        app.MapGet("/api/directory/employees/{key}/relations", async (string key, HttpContext http, IPopDbContext db,
            ICalendarLeaveService leave, CancellationToken ct) =>
        {
            var callerNik = http.User.FindFirst("nik")?.Value;
            if (string.IsNullOrEmpty(callerNik)) return Results.Unauthorized();
            // A normal user addresses people by user id (or their own NIK): another NIK is "not found" (no NIK oracle).
            var admin = await DirectoryPeople.CanSeeNikAsync(http, db, ct);
            var rel = await DirectoryPeople.RelationsCore(db, key, leave, admin, callerNik, ct);
            if (rel is null) return Results.Json(new { code = "user_not_found", message = "User not found." }, statusCode: 404);
            return Results.Ok(new
            {
                manager = rel.Manager is { } m ? DirectoryPeople.ForViewer(m, admin) : null,
                reports = rel.Reports.Select(r => DirectoryPeople.ForViewer(r, admin)).ToList(),
            });
        }).RequireAuthorization().RequirePermission("directory.read");

        // GET /api/directory/employees/export.csv — ekspor CSV dari himpunan hasil yang
        // SAMA dengan filter halaman (q/divisionCode/presence/dst). Server-side agar
        // seluruh hasil (bukan satu halaman) ikut serta dan ada jejak audit.
        // Export is for an Admin only (owner 2026-12-22), decided here from the database, not by hiding the button.
        app.MapGet("/api/directory/employees/export.csv", async (HttpContext http, string? q, string? departmentCode,
            string? siteCode, string? divisionCode, string? presence, string? manager, string? sort, bool? desc,
            bool? favorites, bool? grouped, bool? dataFix, IPopDbContext db, ICalendarLeaveService leave, CancellationToken ct) =>
        {
            var callerNik = http.User.FindFirst("nik")?.Value;
            if (string.IsNullOrEmpty(callerNik)) return Results.Unauthorized();
            if (!await DirectoryPeople.CanSeeNikAsync(http, db, ct))
                return Results.Json(new { code = "forbidden", message = "Only an administrator can export the directory." }, statusCode: 403);

            var items = await FilteredEmployeesCore(q, departmentCode, siteCode, divisionCode, presence, manager,
                sort, desc, callerNik, db, ct, favorites, grouped, leave, admin: true, dataFix: dataFix == true);

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Name;Department;Section;Site;Email;Extension;Location;Status");
            foreach (var e in items)
            {
                ct.ThrowIfCancellationRequested();
                sb.AppendLine(string.Join(';', CsvField(e.Name),
                    CsvField(e.Department), CsvField(e.Section), CsvField(e.Site), CsvField(e.Email), CsvField(e.Extension),
                    CsvField(e.Location), CsvField(e.Status)));
            }

            db.AuditLogs.Add(new IPop.Core.Entities.AuditLog
            {
                ActorNik = callerNik, Action = "directory.export_csv", Entity = "Directory",
                EntityId = $"q={q ?? ""};div={divisionCode ?? ""};presence={presence ?? ""};n={items.Length}",
                IpAddress = http.Connection.RemoteIpAddress?.ToString(), CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync(ct);

            // BOM UTF-8 agar Excel membaca aksen dengan benar.
            var bytes = System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
            return Results.File(bytes, "text/csv; charset=utf-8", $"directory-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv");
        }).RequireAuthorization().RequirePermission("directory.read");

        // Employee directory listing: name/NIK search, department/site/division filters, presence
        // filter, sort, and paging. Same ILIKE-escape pattern as /divisions and /member-search.
        app.MapGet("/api/directory/employees", async (HttpContext http, string? q, string? departmentCode,
            string? siteCode, string? divisionCode, string? presence, string? manager, string? sort, bool? desc, int? page,
            int? pageSize, bool? favorites, bool? grouped, bool? picker, bool? scopeFirst, bool? dataFix, IPopDbContext db,
            ICalendarLeaveService leave, IMemoryCache cache, CancellationToken ct) =>
        {
            // Item 230 step C: NIK and manager NIK for an Admin only; rows carry UserId / ManagerId for everyone.
            var admin = await DirectoryPeople.CanSeeNikAsync(http, db, ct);
            if (dataFix == true && !admin)
                return Results.Json(new { code = "forbidden", message = "Only an administrator can see this list." }, statusCode: 403);
            var result = await EmployeesCore(q, departmentCode, siteCode, divisionCode, presence, manager, sort, desc,
                page, pageSize, http.User.FindFirst("nik")?.Value, db, ct, favorites, grouped, leave, admin,
                picker == true, scopeFirst == true, dataFix == true,
                picker == true ? null : await HiddenAccounts.IdsAsync(db, ct, cache));
            return Results.Ok(admin ? result : result with { Items = result.Items.Select(e => DirectoryPeople.ForViewer(e, false)).ToArray() });
        }).RequireAuthorization().RequirePermission("directory.read").CompressList();

        // Structure tree: Site ▸ Department ▸ Division with live member counts, for the
        // Directory master-detail nav. A (Site, Department) pairing only appears if an active
        // Division links them — a Department can thus appear under more than one Site.
        app.MapGet("/api/directory/structure", async (HttpContext http, IPopDbContext db, ICalendarLeaveService leave, IMemoryCache cache,
            CancellationToken ct) =>
        {
            var hidden = await HiddenAccounts.IdsAsync(db, ct, cache);
            var structure = await GetStructureCore(db, ct, leave, hidden);
            return Results.Ok(await DirectoryPeople.CanSeeNikAsync(http, db, ct)
                ? structure with { DataFix = hidden.Count }
                : structure);
        }).RequireAuthorization().RequirePermission("directory.read").CompressList();

        // Just the online/busy/away totals. Presence changes refresh these, not the whole org tree: every sign-in used
        // to make every open Directory tab re-read all sites, departments, divisions and per-division counts.
        app.MapGet("/api/directory/presence-counts", async (IPopDbContext db, ICalendarLeaveService leave, CancellationToken ct) =>
            Results.Ok(await GetPresenceCountsCore(db, ct, leave))
        ).RequireAuthorization().RequirePermission("directory.read");

        // Mail composer: department / site / email / photo for people it holds by key only (a draft or a reply brings names).
        app.MapPost("/api/directory/member-lookup", async (DirectoryPeople.MemberLookupRequest req, HttpContext http, IPopDbContext db, CancellationToken ct) =>
            Results.Ok(await DirectoryPeople.LookupMembersCore(req.Niks, req.UserIds, await DirectoryPeople.CanSeeNikAsync(http, db, ct), db, ct))
        ).RequireAuthorization().RequirePermission("directory.read");

        // Division search: which divisions contain a name/NIK match, with per-division match
        // counts. Same ILIKE-escaping as /employees and /member-search. Npgsql-only ILike;
        // see SearchDivisionsCore for why this path is untestable on the SQLite TestDb seam.
        app.MapGet("/api/directory/divisions", async (string? q, IPopDbContext db, IMemoryCache cache, CancellationToken ct) =>
            Results.Ok(await SearchDivisionsCore(q, db, ct, cache))
        ).RequireAuthorization().RequirePermission("directory.read");

        // Member picker: every people picker (Mail, Calendar, Calls, Projects, News) and the /admin pickers (full=true).
        app.MapGet("/api/directory/member-search", async (string? q, bool? full, HttpContext http, IPopDbContext db,
            IPop.Application.Rbac.IPermissionEvaluator perms, CancellationToken ct) =>
            Results.Ok(await DirectoryPeople.MemberSearchCore(q, full, http, db, perms, ct))
        ).RequireAuthorization().RequirePermission("directory.read").CompressList();

        // Custom directory groups — read-only for everyone, admin edits via /api/admin/dir-groups.
        app.MapGet("/api/directory/dir-groups", async (IPopDbContext db, ICalendarLeaveService leave, CancellationToken ct) =>
        {
            var now = DateTime.UtcNow;
            var onLeave = await leave.GetEveryoneOnLeaveAsync(ct);
            var groups = await db.DirGroups
                .Include(g => g.Members).ThenInclude(m => m.User).ThenInclude(u => u.Department)
                .Include(g => g.Members).ThenInclude(m => m.User).ThenInclude(u => u.Site)
                .Where(g => g.IsActive).OrderBy(g => g.SortOrder).ToListAsync(ct);
            return groups.Select(g => new DirGroupDto(
                g.Id, g.Name, g.ParentId, g.SortOrder, g.IsActive,
                g.Members.Select(m => new DirGroupMemberDto(
                    "", m.User.Name, null, // NIK is not shown to users (office rule); no client reads it here
                    m.User.Department?.Name, m.User.Site?.Name,
                    PresenceStatus.ComputeStatusWithLeave(m.User.PresenceLastSeenAt, m.User.PresenceManualStatus, now, m.User.PresenceIsIdle,
                        onLeave.For(m.UserId).OnLeave)
                )).ToArray()
            )).ToArray();
        }).RequireAuthorization().RequirePermission("directory.read").CompressList();

        // Org chart — read-only for everyone, admin edits via /api/admin/org-nodes.
        app.MapGet("/api/directory/org-tree", async (IPopDbContext db, ICalendarLeaveService leave, CancellationToken ct) =>
        {
            var now = DateTime.UtcNow;
            var onLeave = await leave.GetEveryoneOnLeaveAsync(ct);
            var nodes = await db.OrgNodes
                .Include(n => n.Members).ThenInclude(m => m.User).ThenInclude(u => u.Department)
                .Include(n => n.Members).ThenInclude(m => m.User).ThenInclude(u => u.Site)
                .Where(n => n.IsActive).OrderBy(n => n.SortOrder).ToListAsync(ct);
            return nodes.Select(n => new OrgNodeDto(
                n.Id, n.Name, n.Title, n.ParentId, n.DepartmentId, n.SortOrder, n.IsActive,
                n.Members.Select(m => new OrgNodeMemberDto(
                    "", m.User.Name, null, // NIK is not shown to users (office rule); no client reads it here
                    m.User.Department?.Name, m.User.Site?.Name,
                    PresenceStatus.ComputeStatusWithLeave(m.User.PresenceLastSeenAt, m.User.PresenceManualStatus, now, m.User.PresenceIsIdle,
                        onLeave.For(m.UserId).OnLeave)
                )).ToArray()
            )).ToArray();
        }).RequireAuthorization().RequirePermission("directory.read").CompressList();

        return app;
    }

    private static bool ById(string? by) => string.Equals(by, "id", StringComparison.OrdinalIgnoreCase);

    private static async Task<IResult> SetFavoriteAsync(string key, bool favorite, HttpContext http, IPopDbContext db, CancellationToken ct)
    {
        var nik = http.User.FindFirst("nik")?.Value;
        if (string.IsNullOrEmpty(nik)) return Results.Unauthorized();
        var (status, body) = await DirectoryPeople.SetFavoriteCore(db, nik, key, favorite, await DirectoryPeople.CanSeeNikAsync(http, db, ct), ct);
        return status == 401 ? Results.Unauthorized() : Results.Json(body, statusCode: status);
    }

    // Full /api/directory/employees query: people search (DirectoryMatch) plus department/site/division exact-code
    // filters, presence filter (applied in-memory since ComputeStatus isn't translatable), sort, and paging.
    // picker = the people pickers of other modules (Mail address book): name/extension search, every account.
    internal static async Task<DirectoryPage> EmployeesCore(string? q, string? departmentCode, string? siteCode,
        string? divisionCode, string? presence, string? manager, string? sort, bool? desc, int? page, int? pageSize,
        string? callerNik, IPopDbContext db, CancellationToken ct, bool? favorites = null, bool? grouped = null,
        ICalendarLeaveService? leave = null, bool admin = false, bool picker = false, bool scopeFirst = false,
        bool dataFix = false, List<Guid>? hidden = null)
    {
        q = PeopleSearch.NormalizeQuery(q);
        var p = Math.Max(1, page ?? 1);
        var size = Math.Clamp(pageSize ?? 120, 1, 5000);
        // The ordinary alphabetical list is the hot path. Previously it materialized every active
        // employee (including PasswordHash and unrelated fields) before taking one page.
        // Keep complex presence/group/filter semantics on the existing path below.
        if (string.IsNullOrWhiteSpace(q) && string.IsNullOrWhiteSpace(departmentCode)
            && string.IsNullOrWhiteSpace(siteCode) && string.IsNullOrWhiteSpace(divisionCode)
            && string.IsNullOrWhiteSpace(presence) && string.IsNullOrWhiteSpace(manager)
            && favorites != true && grouped != true && !dataFix && !string.Equals(sort, "status", StringComparison.OrdinalIgnoreCase))
            return await AlphabeticalEmployeePage(db, callerNik, p, size, desc == true, ct, leave, picker, hidden, admin);
        var set = await FilteredSetCore(q, departmentCode, siteCode, divisionCode, presence, manager,
            sort, desc, callerNik, db, ct, favorites, grouped, leave, admin, picker, scopeFirst, dataFix, hidden);
        return new DirectoryPage(set.Items.Length, p, size,
            set.Items.Skip((int)Math.Min((long)(p - 1) * size, int.MaxValue)).Take(size).ToArray(), set.InScope, set.Fuzzy);
    }

    private static async Task<DirectoryPage> AlphabeticalEmployeePage(IPopDbContext db, string? callerNik,
        int page, int size, bool descending, CancellationToken ct, ICalendarLeaveService? leave = null, bool everyAccount = false,
        List<Guid>? hidden = null, bool admin = false)
    {
        var active = db.Users.AsNoTracking().Where(u => u.IsActive);
        if (!everyAccount)
        {
            hidden ??= await HiddenAccounts.IdsAsync(db, ct);
            if (hidden.Count > 0) active = active.Where(u => !hidden.Contains(u.Id));
        }
        var total = await active.CountAsync(ct);
        // A leading apostrophe is not a letter (PersonName.SortKey).
        var ordered = descending ? active.OrderByDescending(u => u.Name.TrimStart('\'')).ThenBy(u => u.Id)
            : active.OrderBy(u => u.Name.TrimStart('\'')).ThenBy(u => u.Id);
        var rows = await ordered.Skip((int)Math.Min((long)(page - 1) * size, int.MaxValue)).Take(size)
            .Select(u => new
            {
                u.Id, u.Nik, u.Name, u.Email, u.Extension, u.Location, u.PhotoPath, u.ManagerNik, u.Position,
                u.DepartmentId, u.DivisionId,
                DepartmentName = u.Department != null ? u.Department.Name : null,
                DepartmentCode = u.Department != null ? u.Department.Code : null,
                DivisionName = u.Division != null ? u.Division.Name : null,
                DivisionCode = u.Division != null ? u.Division.Code : null,
                DivisionDepartmentName = u.Division != null && u.Division.Department != null ? u.Division.Department.Name : null,
                DivisionDepartmentCode = u.Division != null && u.Division.Department != null ? u.Division.Department.Code : null,
                SiteName = u.SiteId != null ? (u.Site != null ? u.Site.Name : null)
                    : (u.Division != null && u.Division.Site != null ? u.Division.Site.Name : null),
                SiteCode = u.SiteId != null ? (u.Site != null ? u.Site.Code : null)
                    : (u.Division != null && u.Division.Site != null ? u.Division.Site.Code : null),
                u.PresenceLastSeenAt, u.PresenceManualStatus, u.PresenceIsIdle, u.PresenceLastBeatAt,
                // Historically manager names were resolved only within the matching active set.
                ManagerName = db.Users.Where(m => m.IsActive && m.Nik == u.ManagerNik).Select(m => m.Name).FirstOrDefault(),
                ManagerId = db.Users.Where(m => m.IsActive && m.Nik == u.ManagerNik).Select(m => (Guid?)m.Id).FirstOrDefault(),
                IsFavorite = callerNik != null && db.UserFavoriteContacts.Any(f => f.User.Nik == callerNik && f.ContactNik == u.Nik)
            }).ToListAsync(ct);
        var now = DateTime.UtcNow;
        var onLeave = await OnLeaveAsync(db, leave, ct);
        var items = rows.Select(u => new DirectoryEmployee(
            u.Nik, u.Name, admin ? u.Position : null,
            u.DepartmentName ?? u.DivisionDepartmentName ?? u.DivisionName,
            u.DepartmentCode ?? u.DivisionDepartmentCode, u.SiteName, u.SiteCode, u.ManagerName,
            u.Email, u.Extension, u.Location,
            PresenceStatus.ComputeStatusWithLeave(u.PresenceLastSeenAt, u.PresenceManualStatus, now, u.PresenceIsIdle, onLeave.For(u.Id).OnLeave),
            null, u.PhotoPath, u.IsFavorite, u.ManagerNik, u.Id,
            u.DivisionId != null && (u.DepartmentId != null || u.DivisionDepartmentName != null) ? u.DivisionName : null,
            PresenceStatus.LastSeen(u.PresenceLastBeatAt, u.PresenceLastSeenAt),
            u.DivisionId is Guid division ? $"division:{division:D}"
                : u.DepartmentId is Guid department ? $"department:{department:D}" : null,
            u.DivisionName ?? u.DepartmentName, onLeave.For(u.Id).BackOn, u.ManagerId, DivisionCode: u.DivisionCode)).ToArray();
        return new DirectoryPage(total, page, size, items);
    }

    internal sealed record FilteredSet(DirectoryEmployee[] Items, int? InScope, bool Fuzzy);

    // The complete matching/ordered set is shared by paging and export. Never cap exports here.
    internal static async Task<DirectoryEmployee[]> FilteredEmployeesCore(string? q, string? departmentCode,
        string? siteCode, string? divisionCode, string? presence, string? manager, string? sort, bool? desc,
        string? callerNik, IPopDbContext db, CancellationToken ct, bool? favorites = null, bool? grouped = null,
        ICalendarLeaveService? leave = null, bool admin = false, bool picker = false, bool dataFix = false)
        => (await FilteredSetCore(q, departmentCode, siteCode, divisionCode, presence, manager, sort, desc, callerNik,
            db, ct, favorites, grouped, leave, admin, picker, scopeFirst: false, dataFix, hidden: null)).Items;

    private static async Task<FilteredSet> FilteredSetCore(string? q, string? departmentCode,
        string? siteCode, string? divisionCode, string? presence, string? manager, string? sort, bool? desc,
        string? callerNik, IPopDbContext db, CancellationToken ct, bool? favorites, bool? grouped,
        ICalendarLeaveService? leave, bool admin, bool picker, bool scopeFirst, bool dataFix, List<Guid>? hidden)
    {
        q = PeopleSearch.NormalizeQuery(q);
        var query = db.Users.Include(u => u.Department).Include(u => u.Site)
            .Include(u => u.Division).ThenInclude(d => d!.Site)
            .Include(u => u.Division).ThenInclude(d => d!.Department)
            .AsNoTracking().Where(u => u.IsActive);
        if (!picker)
        {
            hidden ??= await HiddenAccounts.IdsAsync(db, ct);
            if (dataFix) query = query.Where(u => hidden.Contains(u.Id));
            else if (hidden.Count > 0) query = query.Where(u => !hidden.Contains(u.Id));
        }
        var searching = !string.IsNullOrWhiteSpace(q);
        if (searching && picker)
        {
            var pat = LikePattern(q!);
            query = query.Where(u => EF.Functions.ILike(u.Name, pat, @"\")
                || (u.Extension != null && EF.Functions.ILike(u.Extension, pat, @"\")));
        }
        var unscoped = query;
        // departmentCode / siteCode take a comma-separated list (the mail address book's multi-select):
        // any of the departments AND any of the sites.
        var deptCodes = SplitCodes(departmentCode);
        if (deptCodes.Count > 0)
        {
            // Parent units include their sub-departments; a Division counts toward its Department.
            var deptIds = new HashSet<Guid>();
            foreach (var code in deptCodes) deptIds.UnionWith(await DepartmentSubtreeIdsAsync(db, code, ct));
            var ids = deptIds.ToList();
            query = query.Where(u => (u.DepartmentId != null && ids.Contains(u.DepartmentId.Value))
                || (u.Division != null && u.Division.DepartmentId != null && ids.Contains(u.Division.DepartmentId.Value)));
        }
        var siteCodes = SplitCodes(siteCode);
        if (siteCodes.Count > 0)
            query = query.Where(u => (u.SiteId != null && u.Site != null && siteCodes.Contains(u.Site.Code))
                || (u.SiteId == null && u.Division != null && u.Division.Site != null
                    && siteCodes.Contains(u.Division.Site.Code)));
        if (!string.IsNullOrWhiteSpace(divisionCode))
            query = query.Where(u => u.Division != null && u.Division.Code == divisionCode.Trim());
        // Searching with a selection (scopeFirst): the selection ranks its people first instead of hiding the others.
        HashSet<Guid>? inScope = null;
        if (searching && scopeFirst && (deptCodes.Count > 0 || siteCodes.Count > 0 || !string.IsNullOrWhiteSpace(divisionCode)))
        {
            inScope = (await query.Select(u => u.Id).ToListAsync(ct)).ToHashSet();
            query = unscoped;
        }
        // Bawahan langsung: hanya pegawai dengan ManagerNik = atasan ini (kartu profil); manager = user id, or a NIK from an
        // Admin (a normal user's own NIK too): any other NIK gives an empty list, never a NIK oracle (item 230 step C2).
        if (!string.IsNullOrWhiteSpace(manager))
        {
            var managerNik = await DirectoryPeople.ResolveNikAsync(db, manager, activeOnly: false, admin, callerNik, ct);
            query = managerNik is null ? query.Where(_ => false) : query.Where(u => u.ManagerNik == managerNik);
        }

        // Correlated owner predicate must run before both count and paging. No caller means
        // no favorites, rather than accidentally exposing another account's private contacts.
        if (favorites == true)
            query = query.Where(u => callerNik != null && db.UserFavoriteContacts
                .Any(f => f.User.Nik == callerNik && f.ContactNik == u.Nik));

        // The search itself reads only the searchable columns; full rows are loaded for the people it found.
        Dictionary<Guid, double>? scores = null;
        var fuzzy = false;
        if (searching && !picker)
        {
            (scores, fuzzy) = await DirectoryFind.SearchAsync(query, q!, admin, ct);
            var found = scores.Keys.ToList();
            query = query.Where(u => found.Contains(u.Id));
        }

        var now = DateTime.UtcNow;
        var onLeave = await OnLeaveAsync(db, leave, ct);
        var rows = (await query.ToListAsync(ct)).Select(u => new
        {
            User = u,
            Status = PresenceStatus.ComputeStatusWithLeave(u.PresenceLastSeenAt, u.PresenceManualStatus, now, u.PresenceIsIdle,
                onLeave.For(u.Id).OnLeave),
        }).ToList();
        if (!string.IsNullOrWhiteSpace(presence)) rows = rows.Where(x => x.Status == presence.Trim()).ToList();
        var names = rows.ToDictionary(x => x.User.Nik, x => x.User.Name);
        var ordered = (sort?.ToLowerInvariant()) switch
        {
            "status" => desc == true
                ? rows.OrderByDescending(x => PresenceRank(x.Status)).ThenBy(x => PersonName.SortKey(x.User.Name)).ThenBy(x => x.User.Id)
                : rows.OrderBy(x => PresenceRank(x.Status)).ThenBy(x => PersonName.SortKey(x.User.Name)).ThenBy(x => x.User.Id),
            // Searching with the default order: best match first, people who are reachable now before the others.
            _ when scores is not null && desc != true => rows.OrderByDescending(x => scores[x.User.Id] + (x.Status == "off" ? 0 : 0.5))
                .ThenBy(x => PersonName.SortKey(x.User.Name)).ThenBy(x => x.User.Id),
            _ => desc == true
                ? rows.OrderByDescending(x => PersonName.SortKey(x.User.Name)).ThenBy(x => x.User.Id)
                : rows.OrderBy(x => PersonName.SortKey(x.User.Name)).ThenBy(x => x.User.Id),
        };
        // Stable grouping precedes person sort; LINQ's stable ordering retains the chosen
        // person order within each actual unit, even when its label matches another unit.
        if (grouped == true && scores is null && (deptCodes.Count > 0 || siteCodes.Count > 0))
            ordered = ordered.OrderBy(x => UnitName(x.User)).ThenBy(x => UnitKey(x.User));
        if (inScope is not null)
            ordered = ordered.OrderBy(x => inScope.Contains(x.User.Id) ? 0 : 1);
        var favNiks = callerNik is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : (await db.UserFavoriteContacts.AsNoTracking()
                .Where(f => f.User.Nik == callerNik)
                .Select(f => f.ContactNik).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // HRIS leaves DepartmentId empty for many users; fall back to their Division's Department,
        // then to the Division itself so the column is never a bare dash when we know something.
        // Manager ids come from every active account: the manager need not be in the filtered set.
        var managerNiks = rows.Select(x => x.User.ManagerNik).OfType<string>().Distinct().ToList();
        var managerIds = (await db.Users.AsNoTracking().Where(m => m.IsActive && managerNiks.Contains(m.Nik))
                .Select(m => new { m.Nik, m.Id }).ToListAsync(ct))
            .GroupBy(m => m.Nik).ToDictionary(g => g.Key, g => g.First().Id);
        ct.ThrowIfCancellationRequested();
        // Position, like the NIK, is for an Admin only: the phone searches this list for both.
        var result = ordered.Select(x => new DirectoryEmployee(
            x.User.Nik, x.User.Name, admin ? x.User.Position : null,
            x.User.Department?.Name ?? x.User.Division?.Department?.Name ?? x.User.Division?.Name,
            x.User.Department?.Code ?? x.User.Division?.Department?.Code,
            (x.User.SiteId is not null ? x.User.Site : x.User.Division?.Site)?.Name,
            (x.User.SiteId is not null ? x.User.Site : x.User.Division?.Site)?.Code,
            x.User.ManagerNik is not null && names.TryGetValue(x.User.ManagerNik, out var managerName) ? managerName : null,
            x.User.Email, x.User.Extension, x.User.Location, x.Status, null, x.User.PhotoPath,
            favNiks.Contains(x.User.Nik), x.User.ManagerNik, x.User.Id,
            x.User.Division is { } dv && (x.User.Department is not null || dv.Department is not null) ? dv.Name : null,
            PresenceStatus.LastSeen(x.User.PresenceLastBeatAt, x.User.PresenceLastSeenAt),
            UnitKey(x.User), UnitName(x.User), onLeave.For(x.User.Id).BackOn,
            x.User.ManagerNik is not null && managerIds.TryGetValue(x.User.ManagerNik, out var managerId) ? (Guid?)managerId : null,
            DivisionCode: x.User.Division?.Code)).ToArray();
        return new FilteredSet(result, inScope is null ? null : rows.Count(x => inScope.Contains(x.User.Id)), fuzzy);
    }

    /// Sort by status: on, busy, away, on leave, then off.
    private static int PresenceRank(string status) => status switch
    {
        "on" => 0, "busy" => 1, "away" => 2, PresenceStatus.Leave => 3, _ => 4
    };

    /// Everyone on leave now (#206): the cached service from endpoints, an uncached read when called directly (tests, tools).
    internal static async Task<IReadOnlyDictionary<Guid, LeaveStatus>> OnLeaveAsync(IPopDbContext db, ICalendarLeaveService? leave, CancellationToken ct) =>
        leave is not null ? await leave.GetEveryoneOnLeaveAsync(ct) : await CalendarLeaveLookup.ComputeEveryoneAsync(db, DateTime.UtcNow, ct);

    /// A row built in SQL gets its leave overlay afterwards.
    internal static DirectoryEmployee WithLeave(DirectoryEmployee e, IReadOnlyDictionary<Guid, LeaveStatus> onLeave) =>
        e.UserId is { } id && onLeave.For(id) is (true, var back) ? e with { Status = PresenceStatus.Leave, BackOn = back } : e;

    private static string? UnitKey(Core.Entities.User user) => user.DivisionId is Guid divisionId
        ? $"division:{divisionId:D}"
        : user.DepartmentId is Guid departmentId ? $"department:{departmentId:D}" : null;

    private static string? UnitName(Core.Entities.User user) => user.Division?.Name ?? user.Department?.Name;

    // Full /api/directory/structure query: Site ▸ Department (nested via ParentId, any depth) ▸
    // Division. Every active Site is listed, even with nothing under it yet, so a freshly created
    // org skeleton is visible. A top-level Department sits under its own SiteId plus every Site
    // that hosts one of its subtree's active Divisions. Member counts come from active users per
    // active Division and roll up; users on an inactive Division are neither in the tree nor in
    // NoDivisionCount (they have a non-null DivisionId).
    internal static async Task<DirectoryStructure> GetStructureCore(IPopDbContext db, CancellationToken ct, ICalendarLeaveService? leave = null,
        List<Guid>? hidden = null)
    {
        var sites = await db.Sites.AsNoTracking().Where(s => s.IsActive).ToListAsync(ct);
        var departments = await db.Departments.AsNoTracking().Where(d => d.IsActive).ToListAsync(ct);
        var divisions = await db.Divisions.AsNoTracking().Where(d => d.IsActive).ToListAsync(ct);
        hidden ??= await HiddenAccounts.IdsAsync(db, ct);
        var people = db.Users.Where(u => u.IsActive && !hidden.Contains(u.Id));
        var counts = await people.Where(u => u.DivisionId != null)
            .GroupBy(u => u.DivisionId!.Value)
            .Select(g => new { Id = g.Key, N = g.Count() }).ToListAsync(ct);
        var byDivision = counts.ToDictionary(c => c.Id, c => c.N);
        var noDivisionCount = await people.CountAsync(u => u.DivisionId == null, ct);
        var presence = await GetPresenceCountsCore(db, ct, leave);
        return BuildStructure(sites, departments, divisions, byDivision, noDivisionCount, presence);
    }

    /// Directory-wide presence totals. ComputeStatus is not SQL-translatable, so the two
    /// stored facts are read in one projection and bucketed in memory — one row per active
    /// user, which is far cheaper than the page-at-a-time counting it replaces.
    /// People on leave count only as OnLeave, so Online + Busy + Away + Offline + OnLeave = All.
    internal static async Task<DirectoryPresenceCounts> GetPresenceCountsCore(IPopDbContext db, CancellationToken ct, ICalendarLeaveService? leave = null)
    {
        var now = DateTime.UtcNow;
        var facts = (await db.Users.AsNoTracking().Where(u => u.IsActive)
            .Select(u => new { u.Id, u.Name, u.PresenceLastSeenAt, u.PresenceManualStatus, u.PresenceIsIdle })
            .ToListAsync(ct)).Where(u => DirectoryAccounts.IsPerson(u.Name)).ToList();
        var onLeave = await OnLeaveAsync(db, leave, ct);

        int online = 0, busy = 0, away = 0, offline = 0, leaveCount = 0;
        foreach (var f in facts)
        {
            switch (PresenceStatus.ComputeStatusWithLeave(f.PresenceLastSeenAt, f.PresenceManualStatus, now, f.PresenceIsIdle, onLeave.For(f.Id).OnLeave))
            {
                case "on": online++; break;
                case "busy": busy++; break;
                case "away": away++; break;
                case PresenceStatus.Leave: leaveCount++; break;
                default: offline++; break;
            }
        }
        return new DirectoryPresenceCounts(facts.Count, online, busy, away, offline, leaveCount);
    }

    // Pure nesting step, internal so tests can exercise tree shape without the DB. Inputs are the
    // active rows only; a Department whose parent is inactive (or missing) is dropped with its
    // subtree rather than promoted to the top. Siblings sort by SortOrder (0 = after the ordered
    // ones), then Name. A Department placed under several Sites shows only that Site's Divisions
    // in each copy; empty branches show under the root's home Site (its SiteId).
    internal static DirectoryStructure BuildStructure(IEnumerable<Core.Entities.Site> activeSites,
        IEnumerable<Core.Entities.Department> activeDepartments, IEnumerable<Core.Entities.Division> activeDivisions,
        IReadOnlyDictionary<Guid, int> memberCountByDivisionId, int noDivisionCount,
        DirectoryPresenceCounts? presenceCounts = null)
    {
        var siteList = activeSites.ToList();
        var siteIds = siteList.Select(s => s.Id).ToHashSet();
        var depts = activeDepartments.ToList();
        var deptIds = depts.Select(d => d.Id).ToHashSet();
        var divs = activeDivisions.Where(d => d.DepartmentId is Guid dep && deptIds.Contains(dep)
            && d.SiteId is Guid site && siteIds.Contains(site)).ToList();
        var childrenOf = depts.Where(d => d.ParentId is not null).ToLookup(d => d.ParentId!.Value);
        var divsOf = divs.ToLookup(d => d.DepartmentId!.Value);
        static int Rank(int sortOrder) => sortOrder == 0 ? int.MaxValue : sortOrder;

        // Sites hosting at least one Division anywhere in the subtree (`seen` guards ParentId cycles).
        HashSet<Guid> SubtreeSites(Guid deptId, HashSet<Guid> seen)
        {
            var result = divsOf[deptId].Select(d => d.SiteId!.Value).ToHashSet();
            if (!seen.Add(deptId)) return result;
            foreach (var c in childrenOf[deptId]) result.UnionWith(SubtreeSites(c.Id, seen));
            return result;
        }

        DirectoryDepartmentNode? Node(Core.Entities.Department d, Guid siteId, Guid homeSiteId, HashSet<Guid> path)
        {
            if (!path.Add(d.Id)) return null;
            // The home Site shows the whole branch; other Sites only branches with Divisions there.
            if (siteId != homeSiteId && !SubtreeSites(d.Id, []).Contains(siteId))
            { path.Remove(d.Id); return null; }
            var divNodes = divsOf[d.Id].Where(x => x.SiteId == siteId)
                .OrderBy(x => Rank(x.SortOrder)).ThenBy(x => x.Name)
                .Select(x => new DirectoryDivisionNode(x.Code, x.Name, memberCountByDivisionId.GetValueOrDefault(x.Id)))
                .ToArray();
            var children = childrenOf[d.Id].OrderBy(c => Rank(c.SortOrder)).ThenBy(c => c.Name)
                .Select(c => Node(c, siteId, homeSiteId, path)).OfType<DirectoryDepartmentNode>().ToArray();
            path.Remove(d.Id);
            return new DirectoryDepartmentNode(d.Code, d.Name,
                divNodes.Sum(x => x.MemberCount) + children.Sum(x => x.MemberCount), divNodes, children);
        }

        var roots = depts.Where(d => d.ParentId is null).OrderBy(d => Rank(d.SortOrder)).ThenBy(d => d.Name).ToList();
        var sites = siteList.Select(site =>
        {
            var deptNodes = roots
                .Where(r => r.SiteId == site.Id || SubtreeSites(r.Id, []).Contains(site.Id))
                .Select(r => Node(r, site.Id, r.SiteId ?? Guid.Empty, []))
                .OfType<DirectoryDepartmentNode>().ToArray();
            return new DirectorySiteNode(site.Code, site.Name, deptNodes.Sum(x => x.MemberCount), deptNodes);
        }).OrderBy(x => x.Name).ToArray();
        return new DirectoryStructure(sites, noDivisionCount, presenceCounts);
    }

    // Ids of the Department with this code plus all its descendants, so filtering on a parent
    // unit also returns people placed in its sub-departments.
    private static List<string> SplitCodes(string? csv)
        => string.IsNullOrWhiteSpace(csv)
            ? []
            : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().Take(100).ToList();

    internal static async Task<List<Guid>> DepartmentSubtreeIdsAsync(IPopDbContext db, string code, CancellationToken ct)
    {
        var all = await db.Departments.AsNoTracking().Select(d => new { d.Id, d.ParentId, d.Code }).ToListAsync(ct);
        var root = all.FirstOrDefault(d => d.Code == code);
        if (root is null) return [];
        var childrenOf = all.Where(d => d.ParentId is not null).ToLookup(d => d.ParentId!.Value, d => d.Id);
        var ids = new List<Guid>();
        var stack = new Stack<Guid>([root.Id]);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (ids.Contains(id)) continue;
            ids.Add(id);
            foreach (var c in childrenOf[id]) stack.Push(c);
        }
        return ids;
    }

    // Full /api/directory/divisions?q= query. Empty/whitespace q → [] immediately (200, not 404).
    // Otherwise: same ILIKE-escape pattern as /employees and /member-search; scopes to active
    // users whose Division is active AND whose Department+Site are active (mirrors /structure).
    // EF.Functions.ILike is Npgsql-only — it throws at translation time on SQLite, so the ILIKE
    // branch is not exercisable via TestDb (the repo's only test seam). The blank-query early
    // return and the No-Division-active-filtering of the count are unit-testable; the ILIKE
    // predicate itself is a one-line pass-through identical to the already-untested /employees
    // and /member-search call sites. ponytail: add a Postgres-backed integration test to cover the
    // ILIKE branch if search-filter regressions ever surface.
    internal static async Task<DirectoryDivisionMatch[]> SearchDivisionsCore(string? q, IPopDbContext db, CancellationToken ct,
        IMemoryCache? cache = null)
    {
        q = PeopleSearch.NormalizeQuery(q);
        if (q.Length == 0) return [];
        var pat = LikePattern(q);
        var hidden = await HiddenAccounts.IdsAsync(db, ct, cache);
        var matches = await db.Users.AsNoTracking()
            .Where(u => u.IsActive && !hidden.Contains(u.Id) && u.Division != null && u.Division.IsActive
                && u.Division.Department != null && u.Division.Department.IsActive
                && u.Division.Site != null && u.Division.Site.IsActive)
            .Where(u => EF.Functions.ILike(u.Name, pat, @"\") || EF.Functions.ILike(u.Email, pat, @"\"))
            .Select(u => new { u.Division!.Code, u.Division.Name }).ToListAsync(ct);
        return AggregateDivisionMatches(matches.Select(m => (m.Code, m.Name)));
    }

    // Pure aggregation step of SearchDivisionsCore — group matched (Code,Name) pairs by division
    // code with a per-division match count. Internal so tests can exercise grouping/counting
    // without the EF.Functions.ILike call that can't translate on SQLite.
    internal static DirectoryDivisionMatch[] AggregateDivisionMatches(IEnumerable<(string Code, string Name)> matchedUserDivisions) =>
        matchedUserDivisions.GroupBy(x => x.Code)
            .Select(g => new DirectoryDivisionMatch(g.Key, g.First().Name, g.Count()))
            .OrderBy(x => x.Name).ToArray();

    // Builds a "%escaped%" ILIKE pattern, escaping ILIKE's own metacharacters (\, %, _) with a
    // \ escape char so search terms containing them are matched literally. Shared by /employees,
    // /divisions, and /member-search.
    internal static string LikePattern(string term) =>
        $"%{term.Trim().Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_")}%";

    // CSV field escaping (RFC 4180-ish, separator ';' agar ramah Excel lokal id-ID).
    // Leading = + - @ (or tab/CR) would make Excel evaluate the cell as a formula, so those
    // values get a ' prefix (OWASP CSV injection guidance).
    public static string CsvField(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if ("=+-@\t\r".Contains(value[0])) value = "'" + value;
        return value.Contains(';') || value.Contains('"') || value.Contains('\n') || value.Contains('\r')
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;
    }
}
