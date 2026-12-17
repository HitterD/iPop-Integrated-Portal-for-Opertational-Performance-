using System.Text.Json;
using System.Text.Json.Nodes;
using IPop.Application.Projects;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Search;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IPop.Api.Endpoints;

/// Office rule (owner, 2026-12-17): NIK and position are for admins only. Every Projects response goes
/// through this filter: for a non-admin it clears each NIK field (a property ending in "nik", or a list
/// ending in "niks") except the caller's own NIK, and every text "position" (job title). Number
/// "position" fields (sort order) are left alone. People are keyed by their user id instead.
/// Step B of item 229; the one exception is the meeting-invitees list (a bare string array, no field
/// names), which feeds Calendar's NIK-only "Schedule meeting" form until Calendar takes user ids.
public static class ProjectNikPrivacy
{
    public static async ValueTask<object?> Filter(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var result = await next(ctx);
        object? value;
        int? status = null;
        switch (result)
        {
            case null or string: return result;
            case IValueHttpResult v when result is IResult:
                value = v.Value;
                status = (result as IStatusCodeHttpResult)?.StatusCode;
                break;
            case IResult: return result;
            default: value = result; break;
        }
        if (value is null or string or Stream or byte[]) return result;

        var http = ctx.HttpContext;
        var db = http.RequestServices.GetRequiredService<IPopDbContext>();
        var (admin, ownNik) = await ViewerAsync(http, db, http.RequestAborted);
        if (admin) return result;

        var options = http.RequestServices.GetService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()?.Value.SerializerOptions
            ?? new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var node = JsonSerializer.SerializeToNode(value, value.GetType(), options);
        if (!Mask(node, ownNik)) return result;
        return TypedResults.Json(node, options, statusCode: status ?? StatusCodes.Status200OK);
    }

    /// GET /api/projects/{id}/meeting-invitees?taskId= — NIKs for "Schedule meeting" (all members, or the task's
    /// assignees). Calendar's meeting form only takes NIKs, so this one list stays on NIK for every member until
    /// Calendar accepts user ids (owner decision 2026-12-18). A bare string array has no named NIK field, so
    /// Filter passes it through. Remove (or switch to user ids) once Calendar is ready.
    public static void MapMeetingInvitees(RouteGroupBuilder g) =>
        g.MapGet("/{id:guid}/meeting-invitees", async (Guid id, Guid? taskId, HttpContext http, IProjectService svc,
            IPopDbContext db, CancellationToken ct) =>
        {
            var userId = IPop.Api.Auth.CurrentUser.IdFromToken(http.User);
            if (userId is null && http.User.FindFirst("nik")?.Value is { Length: > 0 } nik)
                userId = await db.Users.AsNoTracking().Where(u => u.Nik == nik).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
            if (userId is null) return Results.Unauthorized();
            if (await svc.GetProjectAsync(id, userId.Value, ct) is null)
                return Results.Json(new { code = "project_not_found", message = "Not a member of this project." }, statusCode: 404);
            var niks = taskId is { } tid
                ? await db.ProjectTaskAssignees.AsNoTracking().Where(a => a.TaskId == tid && a.Task.ProjectId == id && a.User.IsActive)
                    .OrderBy(a => a.AssignedAt).Select(a => a.User.Nik).ToListAsync(ct)
                : await db.ProjectMembers.AsNoTracking().Where(m => m.ProjectId == id && m.User.IsActive)
                    .OrderBy(m => m.JoinedAt).Select(m => m.User.Nik).ToListAsync(ct);
            return Results.Ok(niks.Distinct().ToArray());
        });

    /// Admin = the "Admin" role (PeopleViewer, same rule as People search). OwnNik = the caller's own NIK.
    internal static async Task<(bool Admin, string? OwnNik)> ViewerAsync(HttpContext http, IPopDbContext db, CancellationToken ct)
    {
        var nik = http.User.FindFirst("nik")?.Value;
        var id = IPop.Api.Auth.CurrentUser.IdFromToken(http.User);
        if (id is null && !string.IsNullOrEmpty(nik))
            id = await db.Users.AsNoTracking().Where(u => u.Nik == nik).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
        if (id is null) return (false, nik);
        if (string.IsNullOrEmpty(nik))
            nik = await db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.Nik).FirstOrDefaultAsync(ct);
        return (await PeopleViewer.CanSeeNikAsync(db, id.Value, ct), nik);
    }

    /// Clears NIK and position fields in place; true when something changed.
    internal static bool Mask(JsonNode? node, string? ownNik)
    {
        var changed = false;
        switch (node)
        {
            case JsonArray arr:
                foreach (var item in arr) changed |= Mask(item, ownNik);
                break;
            case JsonObject obj:
                foreach (var (key, child) in obj.ToList())
                {
                    if (key.EndsWith("nik", StringComparison.OrdinalIgnoreCase))
                    {
                        if (child is JsonValue v && v.TryGetValue<string>(out var s) && !IsOwn(s, ownNik)) { obj[key] = null; changed = true; }
                    }
                    else if (key.EndsWith("niks", StringComparison.OrdinalIgnoreCase) && child is JsonArray list)
                    {
                        var keep = list.Where(x => x is JsonValue xv && xv.TryGetValue<string>(out var n) && IsOwn(n, ownNik))
                            .Select(x => (JsonNode?)JsonValue.Create(x!.GetValue<string>())).ToArray();
                        if (keep.Length != list.Count) { obj[key] = new JsonArray(keep); changed = true; }
                    }
                    else if (key.Equals("position", StringComparison.OrdinalIgnoreCase) && child is JsonValue pv && pv.TryGetValue<string>(out _))
                    {
                        obj[key] = null; changed = true;
                    }
                    else changed |= Mask(child, ownNik);
                }
                break;
        }
        return changed;
    }

    private static bool IsOwn(string? nik, string? ownNik) =>
        !string.IsNullOrEmpty(nik) && !string.IsNullOrEmpty(ownNik) && string.Equals(nik, ownNik, StringComparison.OrdinalIgnoreCase);
}
