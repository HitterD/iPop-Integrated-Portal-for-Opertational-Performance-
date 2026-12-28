using IPop.Api.Rbac;
using IPop.Application.Projects;
using IPop.Application.Realtime;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// The light checklist of a task (theme B2): /api/projects/tasks/{taskId}/checklist. Who may do what is decided in
/// <see cref="IProjectChecklistItems"/> (member writes, Viewer 403, a stranger 403 or 404); this file only maps the
/// error codes to statuses, writes the audit row and tells the other open pages (projectChanged).
/// Not under the NIK privacy filter: there is no person field in any of these answers.
internal static class ProjectLightChecklistEndpoints
{
    private static IResult Error(string? code) => Results.Json(new { code, message = code },
        statusCode: code switch { "forbidden" => 403, "task_not_found" or "item_not_found" => 404, _ => 422 });

    public static void Map(RouteGroupBuilder g)
    {
        // GET — the items of a task in order (any member, Viewer included; a stranger gets 404)
        g.MapGet("/tasks/{taskId:guid}/checklist", async (Guid taskId, HttpContext http, IProjectChecklistItems svc, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await ProjectEndpoints.GetUserIdAsync(http, db);
            if (userId is null) return Results.Unauthorized();
            var items = await svc.ListAsync(userId.Value, taskId, ct);
            return items is null ? Results.NotFound() : Results.Ok(items);
        });

        // POST — add an item at the end
        g.MapPost("/tasks/{taskId:guid}/checklist", (Guid taskId, AddChecklistItemRequest req, HttpContext http, IProjectChecklistItems svc, IPopDbContext db, IRealtime rt, CancellationToken ct) =>
            Run(http, db, rt, "projects.checklist.add", taskId, ct, (user, c) => svc.AddAsync(user, taskId, req.Text, c)))
            .RequirePermission("projects.write");

        // PUT — change the text and/or the tick
        g.MapPut("/tasks/{taskId:guid}/checklist/{itemId:guid}", (Guid taskId, Guid itemId, UpdateChecklistItemRequest req, HttpContext http, IProjectChecklistItems svc, IPopDbContext db, IRealtime rt, CancellationToken ct) =>
            Run(http, db, rt, "projects.checklist.update", taskId, ct, (user, c) => svc.UpdateAsync(user, taskId, itemId, req, c)))
            .RequirePermission("projects.write");

        // DELETE — remove an item (hard: it has no history to restore)
        g.MapDelete("/tasks/{taskId:guid}/checklist/{itemId:guid}", (Guid taskId, Guid itemId, HttpContext http, IProjectChecklistItems svc, IPopDbContext db, IRealtime rt, CancellationToken ct) =>
            Run(http, db, rt, "projects.checklist.delete", taskId, ct, (user, c) => svc.DeleteAsync(user, taskId, itemId, c)))
            .RequirePermission("projects.write");

        // PUT order — { ids: [every item of the task, in the new order] }; a stale list is 422 invalid_order
        g.MapPut("/tasks/{taskId:guid}/checklist/order", (Guid taskId, ReorderChecklistRequest req, HttpContext http, IProjectChecklistItems svc, IPopDbContext db, IRealtime rt, CancellationToken ct) =>
            Run(http, db, rt, "projects.checklist.reorder", taskId, ct, (user, c) => svc.ReorderAsync(user, taskId, req.Ids ?? [], c)))
            .RequirePermission("projects.write");

        // POST make-subtask — the item becomes a subtask of the task and disappears from the checklist (one transaction)
        g.MapPost("/tasks/{taskId:guid}/checklist/{itemId:guid}/make-subtask", (Guid taskId, Guid itemId, HttpContext http, IProjectChecklistItems svc, IPopDbContext db, IRealtime rt, CancellationToken ct) =>
            Run(http, db, rt, "projects.checklist.make-subtask", taskId, ct, (user, c) => svc.MakeSubtaskAsync(user, taskId, itemId, c)))
            .RequirePermission("projects.write");
    }

    private static async Task<IResult> Run<T>(HttpContext http, IPopDbContext db, IRealtime realtime, string action, Guid taskId,
        CancellationToken ct, Func<Guid, CancellationToken, Task<ChecklistResult<T>>> call)
    {
        var userId = await ProjectEndpoints.GetUserIdAsync(http, db);
        if (userId is null) return Results.Unauthorized();
        var result = await call(userId.Value, ct);
        if (!result.Success) return Error(result.Error);

        await ProjectEndpoints.Audit(http, db, action, taskId.ToString(), ct);
        var projectId = await db.ProjectTasks.AsNoTracking().Where(t => t.Id == taskId).Select(t => (Guid?)t.ProjectId).FirstOrDefaultAsync(ct);
        await ProjectEndpoints.PushProjectChangedAsync(db, realtime, projectId);
        return Results.Ok(result.Value);
    }
}
