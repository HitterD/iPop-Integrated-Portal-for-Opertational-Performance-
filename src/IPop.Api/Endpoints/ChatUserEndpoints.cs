using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// Single-person lookups behind the chat pickers and the profile drawer: GET /api/chat/users/{search,directory,{key}}.
/// Office rule (hide-nik-position): NIK and job title are admin-only and are never sent to anyone else; people are told apart by user id / email.
public static class ChatUserEndpoints
{
    public static void Map(RouteGroupBuilder g)
    {
        // GET /api/chat/users/search?q=
        g.MapGet("/users/search", async (string? q, IPopDbContext db, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(q) || q.Trim().Length < 2)
                return Results.Json(new { code = "search_query_too_short", message = "Search query must be at least 2 characters." }, statusCode: 422);

            var term = q.Trim();
            var pat = $"%{EscapeLike(term)}%";

            var users = await db.Users.AsNoTracking()
                .Where(u => u.IsActive &&
                    (EF.Functions.ILike(u.Name, pat) || EF.Functions.ILike(u.Email, pat)))
                .OrderBy(u => u.Name)
                .Take(20)
                .Select(u => new { u.Id, u.Nik, u.Name, u.Email })
                .ToListAsync(ct);

            return Results.Ok(users);
        });

        // GET /api/chat/users/directory?q= — the new-conversation picker shows the whole
        // staff list (not just recent chats), so it needs position + department up front.
        // Excludes the caller: you cannot open a conversation with yourself.
        g.MapGet("/users/directory", async (string? q, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await ChatEndpoints.GetUserIdAsync(http, db);
            if (userId is null) return Results.Unauthorized();

            var query = db.Users.AsNoTracking()
                .Include(u => u.Department)
                .Where(u => u.IsActive && u.Id != userId.Value);

            if (!string.IsNullOrWhiteSpace(q))
            {
                var pat = $"%{EscapeLike(q.Trim())}%";
                query = query.Where(u => EF.Functions.ILike(u.Name, pat) || EF.Functions.ILike(u.Email, pat));
            }

            var now = DateTime.UtcNow;
            var rows = await query
                .OrderBy(u => u.Name)
                .Take(300)
                .Select(u => new
                {
                    u.Id,
                    u.Nik,
                    u.Name,
                    u.Email,
                    u.PresenceLastSeenAt,
                    u.PresenceManualStatus,
                    u.PresenceIsIdle,
                    Department = u.Department != null ? u.Department.Name : null
                })
                .ToListAsync(ct);

            // ComputeStatus is not translatable, so presence is resolved after the query.
            return Results.Ok(rows.Select(u => new
            {
                u.Id,
                u.Nik,
                u.Name,
                u.Email,
                u.Department,
                PresenceStatus = IPop.Core.Presence.PresenceStatus.ComputeStatus(
                    u.PresenceLastSeenAt, u.PresenceManualStatus, now, u.PresenceIsIdle)
            }));
        });

        // GET /api/chat/users/{nik} — single employee profile for the chat avatar drawer.
        // Returns a DirectoryEmployee-shaped row (camelCase) so the client reuses ProfileDrawer
        // verbatim. Manager resolved Nik → Name via a second lookup (1 row, no N+1).
        // Accepts the user id (deep links carry it instead of the NIK) or, for older callers, a NIK.
        g.MapGet("/users/{nik}", async (string nik, IPopDbContext db, CancellationToken ct) =>
        {
            var users = db.Users.Include(x => x.Department).Include(x => x.Site).AsNoTracking();
            var u = Guid.TryParse(nik, out var uid)
                ? await users.FirstOrDefaultAsync(x => x.Id == uid, ct)
                : await users.FirstOrDefaultAsync(x => x.Nik == nik, ct);
            if (u is null || !u.IsActive)
                return Results.Json(new { code = "user_not_found", message = "User not found." }, statusCode: 404);

            string? manager = null;
            if (!string.IsNullOrEmpty(u.ManagerNik))
                manager = await db.Users.AsNoTracking().Where(x => x.Nik == u.ManagerNik).Select(x => x.Name).FirstOrDefaultAsync(ct);

            var status = IPop.Core.Presence.PresenceStatus.ComputeStatus(u.PresenceLastSeenAt, u.PresenceManualStatus, DateTime.UtcNow, u.PresenceIsIdle);
            return Results.Ok(new IPop.Application.Hris.DirectoryEmployee(
                u.Nik, u.Name, null, u.Department?.Name, u.Department?.Code,
                u.Site?.Name, u.Site?.Code, manager, u.Email, u.Extension, u.Location, status, null, u.PhotoPath, UserId: u.Id,
                LastSeenAt: IPop.Core.Presence.PresenceStatus.LastSeen(u.PresenceLastBeatAt, u.PresenceLastSeenAt)));
        });
    }

    private static string EscapeLike(string query) =>
        query.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
}
