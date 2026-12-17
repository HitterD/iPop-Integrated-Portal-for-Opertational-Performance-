using IPop.Application.Search;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Search;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// People search for the chat sidebar: every match, ranked, 20 per page, with the total from the server.
public static class ChatPeopleEndpoints
{
    /// The payload rows: NIK only for an admin, everyone else gets the opaque photo id and a server-computed tint instead.
    public static List<PeoplePersonDto> Shape(IEnumerable<PeopleRow> rows, bool admin) => rows.Select(r => new PeoplePersonDto(
        r.Id, PeopleViewer.Nik(admin, r.Nik), r.Name, r.Email, r.Department, r.Division, r.Mark, r.PhotoId, PeopleAvatar.ColorFor(r.Nik), r.PresenceStatus, r.BackOn)).ToList();

    /// GET /api/chat/people?q=&amp;page=&amp;pageSize= — colleagues matching q whom the caller has no visible DM with yet
    /// (a DM the caller archived does not count as visible, so that partner is listed).
    /// The caller is never listed. Ranking is shared with Ctrl+K (PeopleSearchQuery).
    public static void Map(RouteGroupBuilder g)
    {
        g.MapGet("/people", async (string? q, int? page, int? pageSize, HttpContext http, IPopDbContext db, [Microsoft.AspNetCore.Mvc.FromServices] ICalendarLeaveService? leave, CancellationToken ct) =>
        {
            var me = IPop.Api.Auth.CurrentUser.IdFromToken(http.User)
                ?? (http.User.FindFirst("nik")?.Value is { Length: > 0 } nik
                    ? (await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Nik == nik, ct))?.Id : null);
            if (me is null) return Results.Unauthorized();

            var text = PeopleSearch.NormalizeQuery(q);
            if (text.Length < SearchModules.MinQueryLength)
                return Results.Json(new { code = "search_query_too_short", message = "Search query must be at least 2 characters." }, statusCode: 422);

            var p = Math.Max(1, page ?? 1);
            var size = Math.Clamp(pageSize ?? PeopleSearch.PageSize, 1, PeopleSearch.MaxPageSize);
            var (rows, total) = await PeopleSearchQuery.PageAsync(db, text, (p - 1) * size, size, me, me, ct, leave);
            var items = Shape(rows, await PeopleViewer.CanSeeNikAsync(db, me.Value, ct));
            return Results.Ok(new PeoplePageDto(items, total, p, size, p * size < total));
        });
    }
}
