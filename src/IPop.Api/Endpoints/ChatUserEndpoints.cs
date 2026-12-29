using IPop.Api.Presence;
using IPop.Infrastructure.Calendar;
using IPop.Application.Hris;
using IPop.Application.Search;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Search;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// Single-person lookups behind the chat pickers and the profile drawer: GET /api/chat/users/{search,directory,{key}}.
/// Office rule (hide-nik-position): NIK and job title are admin-only and are never sent to anyone else; people are told apart by user id / email.
public static class ChatUserEndpoints
{
    /// One /users/search hit. Nik is filled for an Admin only; everyone else identifies the person by Id (and Email).
    public sealed record SearchHit(Guid Id, string? Nik, string Name, string? Email, string? PhotoId, string AvatarColor);

    /// One /users/directory row. Nik is admin-only; the avatar comes from PhotoId (the opaque photo guid, as in /api/chat/people)
    /// and AvatarColor (tint the server derives from the NIK so the client does not need it).
    public sealed record DirectoryRow(Guid Id, string? Nik, string Name, string? Email, string? Department, string PresenceStatus,
        string? PhotoId, string AvatarColor, DateOnly? BackOn = null);

    public static List<SearchHit> ShapeSearch(IEnumerable<(Guid Id, string Nik, string Name, string? Email, string? PhotoPath)> rows, bool admin) =>
        rows.Select(u => new SearchHit(u.Id, PeopleViewer.Nik(admin, u.Nik), u.Name, u.Email, u.PhotoPath, PeopleAvatar.ColorFor(u.Nik))).ToList();

    public static DirectoryRow ShapeDirectory(Guid id, string nik, string name, string? email, string? department, string presence,
        string? photoPath, bool admin, DateOnly? backOn = null) =>
        new(id, PeopleViewer.Nik(admin, nik), name, email, department, presence, photoPath, PeopleAvatar.ColorFor(nik), backOn);

    /// The profile-drawer row. NIK is for an Admin only: everyone else gets an empty Nik and finds the person by UserId.
    /// ManagerNik and Position are never sent here.
    public static DirectoryEmployee ShapeProfile(Core.Entities.User u, string? manager, string status, bool admin, DateOnly? backOn = null) => new(
        admin ? u.Nik : "", u.Name, null, u.Department?.Name, u.Department?.Code,
        u.Site?.Name, u.Site?.Code, manager, u.Email, u.Extension, u.Location, status, null, u.PhotoPath, UserId: u.Id,
        LastSeenAt: IPop.Core.Presence.PresenceStatus.LastSeen(u.PresenceLastBeatAt, u.PresenceLastSeenAt),
        BackOn: backOn, AvatarColor: PeopleAvatar.ColorFor(u.Nik));

    public static void Map(RouteGroupBuilder g)
    {
        // GET /api/chat/users/search?q=
        g.MapGet("/users/search", async (string? q, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(q) || q.Trim().Length < 2)
                return Results.Json(new { code = "search_query_too_short", message = "Search query must be at least 2 characters." }, statusCode: 422);

            var users = await MatchNameOrEmail(db.Users.AsNoTracking().Where(u => u.IsActive), q)
                .OrderBy(u => u.Name)
                .Take(20)
                .Select(u => new { u.Id, u.Nik, u.Name, u.Email, u.PhotoPath })
                .ToListAsync(ct);

            return Results.Ok(ShapeSearch(users.Select(u => (u.Id, u.Nik, u.Name, (string?)u.Email, u.PhotoPath)), ChatEndpoints.CanSeePositions(http)));
        });

        // GET /api/chat/users/directory?q= — the new-conversation picker shows the whole
        // staff list (not just recent chats), so it needs position + department up front.
        // Excludes the caller: you cannot open a conversation with yourself.
        g.MapGet("/users/directory", async (string? q, HttpContext http, IPopDbContext db, [Microsoft.AspNetCore.Mvc.FromServices] ICalendarLeaveService? leave, CancellationToken ct) =>
        {
            var userId = await ChatEndpoints.GetUserIdAsync(http, db);
            if (userId is null) return Results.Unauthorized();

            var query = db.Users.AsNoTracking()
                .Include(u => u.Department)
                .Where(u => u.IsActive && u.Id != userId.Value);

            if (!string.IsNullOrWhiteSpace(q))
                query = MatchNameOrEmail(query, q);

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
                    u.PhotoPath,
                    Department = u.Department != null ? u.Department.Name : null
                })
                .ToListAsync(ct);

            // ComputeStatus is not translatable, so presence is resolved after the query (one cached leave read for all rows).
            var onLeave = await LeavePresence.EveryoneAsync(leave, ct);
            var admin = ChatEndpoints.CanSeePositions(http);
            return Results.Ok(rows.Select(u => ShapeDirectory(u.Id, u.Nik, u.Name, u.Email, u.Department,
                IPop.Core.Presence.PresenceStatus.ComputeStatusWithLeave(u.PresenceLastSeenAt, u.PresenceManualStatus, now, u.PresenceIsIdle, onLeave.For(u.Id).OnLeave),
                u.PhotoPath, admin, onLeave.For(u.Id).BackOn)));
        });

        // GET /api/chat/users/{key} — single employee profile for the chat avatar drawer.
        // Returns a DirectoryEmployee-shaped row (camelCase) so the client reuses ProfileDrawer
        // verbatim. Manager resolved Nik → Name via a second lookup (1 row, no N+1).
        // Accepts the user id (deep links carry it instead of the NIK) or, for older callers, a NIK.
        // The NIK in the answer is for an Admin only (see ShapeProfile).
        g.MapGet("/users/{key}", async (string key, HttpContext http, IPopDbContext db, [Microsoft.AspNetCore.Mvc.FromServices] ICalendarLeaveService? leave,
            [Microsoft.AspNetCore.Mvc.FromServices] Microsoft.Extensions.Options.IOptions<IPop.Application.Chat.ChatPrivacyOptions> privacy, CancellationToken ct) =>
        {
            var users = db.Users.Include(x => x.Department).Include(x => x.Site).AsNoTracking();
            // A NIK is a key for an Admin and for the caller's own NIK only. For anybody else it is refused with the SAME answer as a person that
            // does not exist, so the endpoint cannot be used to ask "is there somebody with this NIK, and who". A user id works for everyone.
            var nikMayBeUsed = !privacy.Value.HideNik || http.User.IsInRole("Admin")
                || string.Equals(key, http.User.FindFirst("nik")?.Value, StringComparison.OrdinalIgnoreCase);
            var u = Guid.TryParse(key, out var uid)
                ? await users.FirstOrDefaultAsync(x => x.Id == uid, ct)
                : nikMayBeUsed ? await users.FirstOrDefaultAsync(x => x.Nik == key, ct) : null;
            if (u is null || !u.IsActive)
                return Results.Json(new { code = "user_not_found", message = "User not found." }, statusCode: 404);

            string? manager = null;
            if (!string.IsNullOrEmpty(u.ManagerNik))
                manager = await db.Users.AsNoTracking().Where(x => x.Nik == u.ManagerNik).Select(x => x.Name).FirstOrDefaultAsync(ct);

            var (onLeave, backOn) = (await LeavePresence.EveryoneAsync(leave, ct)).For(u.Id);
            var status = IPop.Core.Presence.PresenceStatus.ComputeStatusWithLeave(u.PresenceLastSeenAt, u.PresenceManualStatus, DateTime.UtcNow, u.PresenceIsIdle, onLeave);
            return Results.Ok(ShapeProfile(u, manager, status, ChatEndpoints.CanSeePositions(http), backOn));
        });
    }

    /// The escape character must be named: without it EF sends ESCAPE '' and the \ from EscapeLike is ordinary text.
    internal static IQueryable<Core.Entities.User> MatchNameOrEmail(IQueryable<Core.Entities.User> users, string q)
    {
        var pat = $"%{EscapeLike(q.Trim())}%";
        return users.Where(u => EF.Functions.ILike(u.Name, pat, @"\") || EF.Functions.ILike(u.Email, pat, @"\"));
    }

    private static string EscapeLike(string query) =>
        query.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
}
