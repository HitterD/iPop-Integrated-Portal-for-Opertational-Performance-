using IPop.Api.Rbac;
using IPop.Application.Projects;
using IPop.Application.Realtime;
using IPop.Infrastructure.Persistence;

namespace IPop.Api.Endpoints;

/// Saved views (Fase 2c, theme D2), mapped onto the /api/projects group so the NIK privacy filter applies. Who may save, share,
/// change and delete is decided in <see cref="IProjectService"/>: 403 not allowed (Viewers do not save), 404 not there, 422 invalid.
internal static class ProjectSavedViewEndpoints
{
    public static void Map(RouteGroupBuilder g)
    {
        // GET /api/projects/{id}/views — own + shared saved views, with the caller's default marked
        g.MapGet("/{id:guid}/views", async (Guid id, HttpContext http, IProjectService svc, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await ProjectEndpoints.GetUserIdAsync(http, db);
            if (userId is null) return Results.Unauthorized();
            var views = await svc.GetSavedViewsAsync(id, userId.Value, ct);
            return views is not null ? Results.Ok(views) : Error("project_not_found");
        });

        g.MapPost("/{id:guid}/views", async (Guid id, SaveProjectViewRequest req,
            HttpContext http, IProjectService svc, IPopDbContext db, IRealtime realtime, CancellationToken ct) =>
        {
            var userId = await ProjectEndpoints.GetUserIdAsync(http, db);
            if (userId is null) return Results.Unauthorized();
            var result = await svc.CreateSavedViewAsync(userId.Value, id, req, ct);
            if (!result.Success) return Error(result.Error);
            await ProjectEndpoints.Audit(http, db, "projects.view.create", result.View!.Id.ToString(), ct);
            if (result.View.IsShared) await ProjectEndpoints.PushProjectChangedAsync(db, realtime, id);
            return Results.Ok(result.View);
        }).RequirePermission("projects.write");

        g.MapPut("/views/{viewId:guid}", async (Guid viewId, SaveProjectViewRequest req,
            HttpContext http, IProjectService svc, IPopDbContext db, IRealtime realtime, CancellationToken ct) =>
        {
            var userId = await ProjectEndpoints.GetUserIdAsync(http, db);
            if (userId is null) return Results.Unauthorized();
            var result = await svc.UpdateSavedViewAsync(userId.Value, viewId, req, ct);
            if (!result.Success) return Error(result.Error);
            await ProjectEndpoints.Audit(http, db, "projects.view.update", viewId.ToString(), ct);
            await ProjectEndpoints.PushProjectChangedAsync(db, realtime, result.View!.ProjectId);
            return Results.Ok(result.View);
        }).RequirePermission("projects.write");

        g.MapDelete("/views/{viewId:guid}", async (Guid viewId,
            HttpContext http, IProjectService svc, IPopDbContext db, IRealtime realtime, CancellationToken ct) =>
        {
            var userId = await ProjectEndpoints.GetUserIdAsync(http, db);
            if (userId is null) return Results.Unauthorized();
            var projectId = await svc.SavedViewProjectIdAsync(viewId, ct);
            var result = await svc.DeleteSavedViewAsync(userId.Value, viewId, ct);
            if (!result.Success) return Error(result.Error);
            await ProjectEndpoints.Audit(http, db, "projects.view.delete", viewId.ToString(), ct);
            await ProjectEndpoints.PushProjectChangedAsync(db, realtime, projectId);
            return Results.Ok(result);
        }).RequirePermission("projects.write");

        // PUT /api/projects/{id}/views/default  body {viewId} (null clears) — the caller's own default view. Any member, a Viewer too:
        // it is a personal preference, so nothing is pushed to the other members.
        g.MapPut("/{id:guid}/views/default", async (Guid id, SetDefaultViewRequest req,
            HttpContext http, IProjectService svc, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await ProjectEndpoints.GetUserIdAsync(http, db);
            if (userId is null) return Results.Unauthorized();
            var result = await svc.SetDefaultSavedViewAsync(userId.Value, id, req.ViewId, ct);
            return result.Success ? Results.Ok(new { viewId = req.ViewId }) : Error(result.Error);
        });
    }

    private static IResult Error(string? code) => Results.Json(new { code, message = code },
        statusCode: code switch
        {
            "forbidden" => 403,
            not null when code.EndsWith("_not_found") => 404,
            _ => 422,
        });
}
