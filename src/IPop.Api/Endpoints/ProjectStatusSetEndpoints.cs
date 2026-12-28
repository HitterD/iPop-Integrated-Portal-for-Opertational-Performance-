using IPop.Api.Rbac;
using IPop.Application.Realtime;
using IPop.Application.Projects;
using IPop.Infrastructure.Persistence;

namespace IPop.Api.Endpoints;

/// Status sets (theme A2), mapped onto the /api/projects group so the NIK privacy filter and the read permission
/// apply. Who may do what is decided in <see cref="IProjectStatusSetService"/>, not here.
internal static class ProjectStatusSetEndpoints
{
    public static void Map(RouteGroupBuilder g)
    {
        // GET /api/projects/status-sets — built-ins, my sets, my department's team sets
        g.MapGet("/status-sets", async (HttpContext http, IProjectStatusSetService sets, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await ProjectEndpoints.GetUserIdAsync(http, db);
            return userId is null ? Results.Unauthorized() : Results.Ok(await sets.ListAsync(userId.Value, ct));
        });

        // POST /api/projects/status-sets — save a set (name + statuses) as mine
        g.MapPost("/status-sets", async (SaveStatusSetRequest req, HttpContext http, IProjectStatusSetService sets, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await ProjectEndpoints.GetUserIdAsync(http, db);
            if (userId is null) return Results.Unauthorized();
            var result = await sets.CreateAsync(userId.Value, req, ct);
            if (!result.Success) return Error(result.Error);
            await ProjectEndpoints.Audit(http, db, "projects.statusset.create", result.Value!.Id.ToString(), ct);
            return Results.Ok(result.Value);
        }).RequirePermission("projects.write");

        // PUT /api/projects/status-sets/{setId} — creator only
        g.MapPut("/status-sets/{setId:guid}", async (Guid setId, SaveStatusSetRequest req, HttpContext http, IProjectStatusSetService sets, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await ProjectEndpoints.GetUserIdAsync(http, db);
            if (userId is null) return Results.Unauthorized();
            var result = await sets.UpdateAsync(userId.Value, setId, req, ct);
            if (!result.Success) return Error(result.Error);
            await ProjectEndpoints.Audit(http, db, "projects.statusset.update", setId.ToString(), ct);
            return Results.Ok(result.Value);
        }).RequirePermission("projects.write");

        // DELETE /api/projects/status-sets/{setId} — creator only; projects that used it keep their statuses
        g.MapDelete("/status-sets/{setId:guid}", async (Guid setId, HttpContext http, IProjectStatusSetService sets, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await ProjectEndpoints.GetUserIdAsync(http, db);
            if (userId is null) return Results.Unauthorized();
            var result = await sets.DeleteAsync(userId.Value, setId, ct);
            if (!result.Success) return Error(result.Error);
            await ProjectEndpoints.Audit(http, db, "projects.statusset.delete", setId.ToString(), ct);
            return Results.NoContent();
        }).RequirePermission("projects.write");

        // POST /api/projects/{id}/statuses/apply — owner/manager applies a set through the same save as PUT /statuses
        g.MapPost("/{id:guid}/statuses/apply", async (Guid id, ApplyStatusSetRequest req, HttpContext http, IProjectStatusSetService sets,
            IPopDbContext db, IRealtime realtime, CancellationToken ct) =>
        {
            var userId = await ProjectEndpoints.GetUserIdAsync(http, db);
            if (userId is null) return Results.Unauthorized();
            var result = await sets.ApplyAsync(userId.Value, id, req.SetId, ct);
            if (!result.Success) return Error(result.Error);
            await ProjectEndpoints.Audit(http, db, "projects.statuses.apply-set", id.ToString(), ct);
            await ProjectEndpoints.PushProjectChangedAsync(db, realtime, id);
            return Results.Ok(result.Data);
        }).RequirePermission("projects.write");
    }

    /// forbidden / built_in = 403, a missing or hidden set or project = 404, everything else (validation) = 422.
    private static IResult Error(string? code) => Results.Json(new { code, message = code }, statusCode: code switch
    {
        "forbidden" or "built_in" => 403,
        "not_found" or "project_not_found" or "status_set_not_found" => 404,
        _ => 422,
    });
}
