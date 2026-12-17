using IPop.Api.Presence;
using IPop.Api.Rbac;
using IPop.Application.Hris;
using IPop.Core.Presence;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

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
            var me = await db.Users.Include(u => u.Department).Include(u => u.Site)
                .Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
                .AsNoTracking().FirstOrDefaultAsync(u => u.Nik == nik, ct);
            var (meOnLeave, meBackOn) = me is null ? (false, null) : (await leave.GetEveryoneOnLeaveAsync(ct)).For(me.Id);
            return me is null
                ? Results.NotFound()
                : Results.Ok(new DirectoryEmployee(me.Nik, me.Name, null, me.Department?.Name,
                    me.Department?.Code, me.Site?.Name, me.Site?.Code, null, me.Email, me.Extension,
                    me.Location, PresenceStatus.ComputeStatusWithLeave(me.PresenceLastSeenAt,
                        me.PresenceManualStatus, DateTime.UtcNow, me.PresenceIsIdle, meOnLeave),
                    me.UserRoles.Select(ur => ur.Role.Name).ToArray(), me.PhotoPath, UserId: me.Id, BackOn: meBackOn));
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

        // GET /api/directory/favorites → daftar NIK favorit milik pengguna
        app.MapGet("/api/directory/favorites", async (HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var nik = http.User.FindFirst("nik")?.Value;
            if (string.IsNullOrEmpty(nik)) return Results.Unauthorized();
            var rows = await db.UserFavoriteContacts.AsNoTracking()
                .Where(f => f.User.Nik == nik)
                .OrderByDescending(f => f.CreatedAt)
                .Select(f => f.ContactNik)
                .ToListAsync(ct);
            return Results.Ok(rows);
        }).RequireAuthorization().RequirePermission("directory.read");

        // PUT /api/directory/favorites/{nik} — favoritkan (idempotent)
        app.MapPut("/api/directory/favorites/{contactNik}", async (string contactNik, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var nik = http.User.FindFirst("nik")?.Value;
            if (string.IsNullOrEmpty(nik)) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(contactNik) || contactNik.Length > 32)
                return Results.Json(new { code = "invalid_nik", message = "Invalid contact NIK." }, statusCode: 422);
            if (string.Equals(nik, contactNik, StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { code = "cannot_favorite_self", message = "Cannot favorite yourself." }, statusCode: 422);

            var user = await db.Users.FirstOrDefaultAsync(u => u.Nik == nik, ct);
            if (user is null) return Results.Unauthorized();
            // Kontak harus pegawai aktif yang ada di direktori.
            var contactExists = await db.Users.AsNoTracking().AnyAsync(u => u.Nik == contactNik && u.IsActive, ct);
            if (!contactExists)
                return Results.Json(new { code = "contact_not_found", message = "Employee not found." }, statusCode: 404);

            var exists = await db.UserFavoriteContacts.AnyAsync(f => f.UserId == user.Id && f.ContactNik == contactNik, ct);
            if (!exists)
            {
                db.UserFavoriteContacts.Add(new IPop.Core.Entities.UserFavoriteContact
                {
                    Id = Guid.NewGuid(), UserId = user.Id, ContactNik = contactNik, CreatedAt = DateTime.UtcNow
                });
                await db.SaveChangesAsync(ct);
            }
            return Results.Ok(new { nik = contactNik, favorite = true });
        }).RequireAuthorization().RequirePermission("directory.read");

        // DELETE /api/directory/favorites/{nik} — lepas favorit (idempotent: 200 meski belum ada)
        app.MapDelete("/api/directory/favorites/{contactNik}", async (string contactNik, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var nik = http.User.FindFirst("nik")?.Value;
            if (string.IsNullOrEmpty(nik)) return Results.Unauthorized();
            var user = await db.Users.FirstOrDefaultAsync(u => u.Nik == nik, ct);
            if (user is null) return Results.Unauthorized();
            await db.UserFavoriteContacts.Where(f => f.UserId == user.Id && f.ContactNik == contactNik).ExecuteDeleteAsync(ct);
            return Results.Ok(new { nik = contactNik, favorite = false });
        }).RequireAuthorization().RequirePermission("directory.read");

        // GET /api/directory/employees/{nik}/relations — relasi organisasi satu pegawai:
        // atasan langsung + bawahan langsung (ManagerNik tersinkron dari HRIS).
        app.MapGet("/api/directory/employees/{nik}/relations", async (string nik, HttpContext http, IPopDbContext db,
            ICalendarLeaveService leave, CancellationToken ct) =>
        {
            var callerNik = http.User.FindFirst("nik")?.Value;
            if (string.IsNullOrEmpty(callerNik)) return Results.Unauthorized();

            var u = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Nik == nik && x.IsActive, ct);
            if (u is null) return Results.Json(new { code = "user_not_found", message = "User not found." }, statusCode: 404);

            var onLeave = await leave.GetEveryoneOnLeaveAsync(ct);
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
                    PresenceStatus.ComputeStatus(x.PresenceLastSeenAt, x.PresenceManualStatus, DateTime.UtcNow, x.PresenceIsIdle), null, x.PhotoPath, false, null, x.Id))
                .ToListAsync(ct);
            reports = reports.Select(r => WithLeave(r, onLeave)).ToList();

            return Results.Ok(new { manager, reports });
        }).RequireAuthorization().RequirePermission("directory.read");

        // GET /api/directory/employees/export.csv — ekspor CSV dari himpunan hasil yang
        // SAMA dengan filter halaman (q/divisionCode/presence/dst). Server-side agar
        // seluruh hasil (bukan satu halaman) ikut serta dan ada jejak audit.
        app.MapGet("/api/directory/employees/export.csv", async (HttpContext http, string? q, string? departmentCode,
            string? siteCode, string? divisionCode, string? presence, string? manager, string? sort, bool? desc,
            bool? favorites, bool? grouped, IPopDbContext db, ICalendarLeaveService leave, CancellationToken ct) =>
        {
            var callerNik = http.User.FindFirst("nik")?.Value;
            if (string.IsNullOrEmpty(callerNik)) return Results.Unauthorized();

            var items = await FilteredEmployeesCore(q, departmentCode, siteCode, divisionCode, presence, manager,
                sort, desc, callerNik, db, ct, favorites, grouped, leave);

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
            int? pageSize, bool? favorites, bool? grouped, IPopDbContext db, ICalendarLeaveService leave, CancellationToken ct) =>
            Results.Ok(await EmployeesCore(q, departmentCode, siteCode, divisionCode, presence, manager, sort, desc,
                page, pageSize, http.User.FindFirst("nik")?.Value, db, ct, favorites, grouped, leave))
        ).RequireAuthorization().RequirePermission("directory.read");

        // Structure tree: Site ▸ Department ▸ Division with live member counts, for the
        // Directory master-detail nav. A (Site, Department) pairing only appears if an active
        // Division links them — a Department can thus appear under more than one Site.
        app.MapGet("/api/directory/structure", async (IPopDbContext db, ICalendarLeaveService leave, CancellationToken ct) =>
            Results.Ok(await GetStructureCore(db, ct, leave))
        ).RequireAuthorization().RequirePermission("directory.read");

        // Just the online/busy/away totals. Presence changes refresh these, not the whole org tree: every sign-in used
        // to make every open Directory tab re-read all sites, departments, divisions and per-division counts.
        app.MapGet("/api/directory/presence-counts", async (IPopDbContext db, ICalendarLeaveService leave, CancellationToken ct) =>
            Results.Ok(await GetPresenceCountsCore(db, ct, leave))
        ).RequireAuthorization().RequirePermission("directory.read");

        // Division search: which divisions contain a name/NIK match, with per-division match
        // counts. Same ILIKE-escaping as /employees and /member-search. Npgsql-only ILike;
        // see SearchDivisionsCore for why this path is untestable on the SQLite TestDb seam.
        app.MapGet("/api/directory/divisions", async (string? q, IPopDbContext db, CancellationToken ct) =>
            Results.Ok(await SearchDivisionsCore(q, db, ct))
        ).RequireAuthorization().RequirePermission("directory.read");

        // Member picker: admin add-by-name on dir-group / org-node drawers.
        // Public so any directory.read caller can reuse it; admins drive it via the picker.
        app.MapGet("/api/directory/member-search", async (string? q, bool? full, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            // NIK and position are admin-only (office policy): only the /admin pickers ask for
            // full=true, and only an Admin gets it; everyone else matches on name.
            var admin = full == true && http.User.IsInRole("Admin");
            if (string.IsNullOrWhiteSpace(q) || q.Trim().Length < 2) return Results.Ok(Array.Empty<MemberSearchRow>());
            var pat = LikePattern(q);
            return Results.Ok(await db.Users.AsNoTracking().Where(u => u.IsActive)
                .Where(u => EF.Functions.ILike(u.Name, pat, @"\") || (admin && EF.Functions.ILike(u.Nik, pat, @"\")))
                .OrderBy(u => u.Name).Take(8)
                .Select(MemberProjection(admin))
                .ToListAsync(ct));
        }).RequireAuthorization().RequirePermission("directory.read");

        // Mail composer: department / site / email for people it already holds by NIK (a draft or a reply
        // brings only names), so two "Budi Santoso" chips can be told apart. Same fields and the same
        // admin-only position rule as member-search; capped so it stays a cheap lookup.
        app.MapPost("/api/directory/member-lookup", async (MemberLookupRequest req, HttpContext http, IPopDbContext db, CancellationToken ct) =>
            Results.Ok(await LookupMembersCore(req.Niks, req.UserIds, http.User.IsInRole("Admin"), db, ct))
        ).RequireAuthorization().RequirePermission("directory.read");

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
        }).RequireAuthorization().RequirePermission("directory.read");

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
        }).RequireAuthorization().RequirePermission("directory.read");

        return app;
    }

    /// Site falls back to the division's site, like the employee list. Position is admin-only (office policy);
    /// the NIK stays as the key the mail endpoints address people by and is never shown to users.
    public record MemberSearchRow(string Nik, string Name, string? Position, string? Department, Guid? UserId = null,
        string? Site = null, string? Email = null, string? PhotoId = null);
    /// People by user id (preferred) and/or NIK (rows that only have a NIK yet). Together at most MemberLookupMax.
    public record MemberLookupRequest(string[]? Niks, Guid[]? UserIds = null);
    public const int MemberLookupMax = 200;

    internal static System.Linq.Expressions.Expression<Func<IPop.Core.Entities.User, MemberSearchRow>> MemberProjection(bool admin) =>
        u => new MemberSearchRow(u.Nik, u.Name, admin ? u.Position : null, u.Department!.Name, u.Id,
            u.SiteId != null ? (u.Site != null ? u.Site.Name : null)
                : (u.Division != null && u.Division.Site != null ? u.Division.Site.Name : null),
            u.Email, u.PhotoPath);

    internal static async Task<MemberSearchRow[]> LookupMembersCore(string[]? niks, Guid[]? userIds, bool admin, IPopDbContext db, CancellationToken ct)
    {
        var ids = (userIds ?? []).Distinct().Take(MemberLookupMax).ToArray();
        var wanted = (niks ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct().Take(MemberLookupMax - ids.Length).ToArray();
        if (wanted.Length + ids.Length == 0) return [];
        return await db.Users.AsNoTracking().Where(u => u.IsActive && (ids.Contains(u.Id) || wanted.Contains(u.Nik)))
            .Select(MemberProjection(admin)).ToArrayAsync(ct);
    }

    // Full /api/directory/employees query: name/NIK search (same ILIKE-escape pattern as
    // /divisions and /member-search) plus department/site/division exact-code filters, presence
    // filter (applied in-memory since ComputeStatus isn't translatable), sort, and paging.
    internal static async Task<DirectoryPage> EmployeesCore(string? q, string? departmentCode, string? siteCode,
        string? divisionCode, string? presence, string? manager, string? sort, bool? desc, int? page, int? pageSize,
        string? callerNik, IPopDbContext db, CancellationToken ct, bool? favorites = null, bool? grouped = null,
        ICalendarLeaveService? leave = null)
    {
        var p = Math.Max(1, page ?? 1);
        var size = Math.Clamp(pageSize ?? 120, 1, 5000);
        // The ordinary alphabetical list is the hot path. Previously it materialized every active
        // employee (including PasswordHash and unrelated fields) before taking one page.
        // Keep complex presence/group/filter semantics on the existing path below.
        if (string.IsNullOrWhiteSpace(q) && string.IsNullOrWhiteSpace(departmentCode)
            && string.IsNullOrWhiteSpace(siteCode) && string.IsNullOrWhiteSpace(divisionCode)
            && string.IsNullOrWhiteSpace(presence) && string.IsNullOrWhiteSpace(manager)
            && favorites != true && grouped != true && !string.Equals(sort, "status", StringComparison.OrdinalIgnoreCase))
            return await AlphabeticalEmployeePage(db, callerNik, p, size, desc == true, ct, leave);
        var items = await FilteredEmployeesCore(q, departmentCode, siteCode, divisionCode, presence, manager,
            sort, desc, callerNik, db, ct, favorites, grouped, leave);
        return new DirectoryPage(items.Length, p, size,
            items.Skip((int)Math.Min((long)(p - 1) * size, int.MaxValue)).Take(size).ToArray());
    }

    private static async Task<DirectoryPage> AlphabeticalEmployeePage(IPopDbContext db, string? callerNik,
        int page, int size, bool descending, CancellationToken ct, ICalendarLeaveService? leave = null)
    {
        var active = db.Users.AsNoTracking().Where(u => u.IsActive);
        var total = await active.CountAsync(ct);
        var ordered = descending ? active.OrderByDescending(u => u.Name).ThenBy(u => u.Id)
            : active.OrderBy(u => u.Name).ThenBy(u => u.Id);
        var rows = await ordered.Skip((int)Math.Min((long)(page - 1) * size, int.MaxValue)).Take(size)
            .Select(u => new
            {
                u.Id, u.Nik, u.Name, u.Email, u.Extension, u.Location, u.PhotoPath, u.ManagerNik,
                u.DepartmentId, u.DivisionId,
                DepartmentName = u.Department != null ? u.Department.Name : null,
                DepartmentCode = u.Department != null ? u.Department.Code : null,
                DivisionName = u.Division != null ? u.Division.Name : null,
                DivisionDepartmentName = u.Division != null && u.Division.Department != null ? u.Division.Department.Name : null,
                DivisionDepartmentCode = u.Division != null && u.Division.Department != null ? u.Division.Department.Code : null,
                SiteName = u.SiteId != null ? (u.Site != null ? u.Site.Name : null)
                    : (u.Division != null && u.Division.Site != null ? u.Division.Site.Name : null),
                SiteCode = u.SiteId != null ? (u.Site != null ? u.Site.Code : null)
                    : (u.Division != null && u.Division.Site != null ? u.Division.Site.Code : null),
                u.PresenceLastSeenAt, u.PresenceManualStatus, u.PresenceIsIdle, u.PresenceLastBeatAt,
                // Historically manager names were resolved only within the matching active set.
                ManagerName = db.Users.Where(m => m.IsActive && m.Nik == u.ManagerNik).Select(m => m.Name).FirstOrDefault(),
                IsFavorite = callerNik != null && db.UserFavoriteContacts.Any(f => f.User.Nik == callerNik && f.ContactNik == u.Nik)
            }).ToListAsync(ct);
        var now = DateTime.UtcNow;
        var onLeave = await OnLeaveAsync(db, leave, ct);
        var items = rows.Select(u => new DirectoryEmployee(
            u.Nik, u.Name, null,
            u.DepartmentName ?? u.DivisionDepartmentName ?? u.DivisionName,
            u.DepartmentCode ?? u.DivisionDepartmentCode, u.SiteName, u.SiteCode, u.ManagerName,
            u.Email, u.Extension, u.Location,
            PresenceStatus.ComputeStatusWithLeave(u.PresenceLastSeenAt, u.PresenceManualStatus, now, u.PresenceIsIdle, onLeave.For(u.Id).OnLeave),
            null, u.PhotoPath, u.IsFavorite, u.ManagerNik, u.Id,
            u.DivisionId != null && (u.DepartmentId != null || u.DivisionDepartmentName != null) ? u.DivisionName : null,
            PresenceStatus.LastSeen(u.PresenceLastBeatAt, u.PresenceLastSeenAt),
            u.DivisionId is Guid division ? $"division:{division:D}"
                : u.DepartmentId is Guid department ? $"department:{department:D}" : null,
            u.DivisionName ?? u.DepartmentName, onLeave.For(u.Id).BackOn)).ToArray();
        return new DirectoryPage(total, page, size, items);
    }

    // The complete matching/ordered set is shared by paging and export. Never cap exports here.
    internal static async Task<DirectoryEmployee[]> FilteredEmployeesCore(string? q, string? departmentCode,
        string? siteCode, string? divisionCode, string? presence, string? manager, string? sort, bool? desc,
        string? callerNik, IPopDbContext db, CancellationToken ct, bool? favorites = null, bool? grouped = null,
        ICalendarLeaveService? leave = null)
    {
        var query = db.Users.Include(u => u.Department).Include(u => u.Site)
            .Include(u => u.Division).ThenInclude(d => d!.Site)
            .Include(u => u.Division).ThenInclude(d => d!.Department)
            .AsNoTracking().Where(u => u.IsActive);
        if (!string.IsNullOrWhiteSpace(q))
        {
            // Name or IP-phone extension; email is deliberately not searchable (it's hidden in the list).
            var pat = LikePattern(q);
            query = query.Where(u => EF.Functions.ILike(u.Name, pat, @"\")
                || (u.Extension != null && EF.Functions.ILike(u.Extension, pat, @"\")));
        }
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
        // Bawahan langsung: hanya pegawai dengan ManagerNik = NIK ini (kartu profil).
        if (!string.IsNullOrWhiteSpace(manager))
            query = query.Where(u => u.ManagerNik == manager.Trim());

        // Correlated owner predicate must run before both count and paging. No caller means
        // no favorites, rather than accidentally exposing another account's private contacts.
        if (favorites == true)
            query = query.Where(u => callerNik != null && db.UserFavoriteContacts
                .Any(f => f.User.Nik == callerNik && f.ContactNik == u.Nik));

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
                ? rows.OrderByDescending(x => PresenceRank(x.Status)).ThenBy(x => x.User.Name).ThenBy(x => x.User.Id)
                : rows.OrderBy(x => PresenceRank(x.Status)).ThenBy(x => x.User.Name).ThenBy(x => x.User.Id),
            _ => desc == true
                ? rows.OrderByDescending(x => x.User.Name).ThenBy(x => x.User.Id)
                : rows.OrderBy(x => x.User.Name).ThenBy(x => x.User.Id),
        };
        // Stable grouping precedes person sort; LINQ's stable ordering retains the chosen
        // person order within each actual unit, even when its label matches another unit.
        if (grouped == true && (deptCodes.Count > 0 || siteCodes.Count > 0))
            ordered = ordered.OrderBy(x => UnitName(x.User)).ThenBy(x => UnitKey(x.User));
        var favNiks = callerNik is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : (await db.UserFavoriteContacts.AsNoTracking()
                .Where(f => f.User.Nik == callerNik)
                .Select(f => f.ContactNik).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // HRIS leaves DepartmentId empty for many users; fall back to their Division's Department,
        // then to the Division itself so the column is never a bare dash when we know something.
        ct.ThrowIfCancellationRequested();
        return ordered.Select(x => new DirectoryEmployee(
            x.User.Nik, x.User.Name, null,
            x.User.Department?.Name ?? x.User.Division?.Department?.Name ?? x.User.Division?.Name,
            x.User.Department?.Code ?? x.User.Division?.Department?.Code,
            (x.User.SiteId is not null ? x.User.Site : x.User.Division?.Site)?.Name,
            (x.User.SiteId is not null ? x.User.Site : x.User.Division?.Site)?.Code,
            x.User.ManagerNik is not null && names.TryGetValue(x.User.ManagerNik, out var managerName) ? managerName : null,
            x.User.Email, x.User.Extension, x.User.Location, x.Status, null, x.User.PhotoPath,
            favNiks.Contains(x.User.Nik), x.User.ManagerNik, x.User.Id,
            x.User.Division is { } dv && (x.User.Department is not null || dv.Department is not null) ? dv.Name : null,
            PresenceStatus.LastSeen(x.User.PresenceLastBeatAt, x.User.PresenceLastSeenAt),
            UnitKey(x.User), UnitName(x.User), onLeave.For(x.User.Id).BackOn)).ToArray();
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
    private static DirectoryEmployee WithLeave(DirectoryEmployee e, IReadOnlyDictionary<Guid, LeaveStatus> onLeave) =>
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
    internal static async Task<DirectoryStructure> GetStructureCore(IPopDbContext db, CancellationToken ct, ICalendarLeaveService? leave = null)
    {
        var sites = await db.Sites.AsNoTracking().Where(s => s.IsActive).ToListAsync(ct);
        var departments = await db.Departments.AsNoTracking().Where(d => d.IsActive).ToListAsync(ct);
        var divisions = await db.Divisions.AsNoTracking().Where(d => d.IsActive).ToListAsync(ct);
        var counts = await db.Users.Where(u => u.IsActive && u.DivisionId != null)
            .GroupBy(u => u.DivisionId!.Value)
            .Select(g => new { Id = g.Key, N = g.Count() }).ToListAsync(ct);
        var byDivision = counts.ToDictionary(c => c.Id, c => c.N);
        var noDivisionCount = await db.Users.CountAsync(u => u.IsActive && u.DivisionId == null, ct);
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
        var facts = await db.Users.AsNoTracking().Where(u => u.IsActive)
            .Select(u => new { u.Id, u.PresenceLastSeenAt, u.PresenceManualStatus, u.PresenceIsIdle })
            .ToListAsync(ct);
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
    internal static async Task<DirectoryDivisionMatch[]> SearchDivisionsCore(string? q, IPopDbContext db, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(q)) return [];
        var pat = LikePattern(q);
        var matches = await db.Users.AsNoTracking()
            .Where(u => u.IsActive && u.Division != null && u.Division.IsActive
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
