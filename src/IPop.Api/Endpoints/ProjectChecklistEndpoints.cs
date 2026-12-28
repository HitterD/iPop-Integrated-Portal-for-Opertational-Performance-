using IPop.Api.Rbac;
using IPop.Application.Projects;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// Checklist items are subtasks: add / rename / tick / delete go through the task endpoints in
/// ProjectEndpoints. Only the order of a checklist has its own route. The light checklist (theme B2) is in
/// ProjectLightChecklistEndpoints.
public static class ProjectChecklistEndpoints
{
    public static IEndpointRouteBuilder MapProjectChecklist(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/projects").RequireAuthorization().RequirePermission("projects.read");

        // PUT /api/projects/tasks/{taskId}/subtasks/order — { ids: [every live item of the task, in the new order] }
        g.MapPut("/tasks/{taskId:guid}/subtasks/order", async (Guid taskId, ReorderSubtasksRequest req,
            HttpContext http, IProjectService svc, IPopDbContext db, IRealtime realtime, CancellationToken ct) =>
        {
            var userId = IPop.Api.Auth.CurrentUser.IdFromToken(http.User);
            if (userId is null)
            {
                var nik = http.User.FindFirst("nik")?.Value;
                if (!string.IsNullOrEmpty(nik))
                    userId = await db.Users.AsNoTracking().Where(u => u.Nik == nik).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
            }
            if (userId is null) return Results.Unauthorized();

            var result = await svc.ReorderSubtasksAsync(userId.Value, taskId, req.Ids ?? [], ct);
            if (!result.Success)
            {
                var statusCode = result.Error switch { "forbidden" => 403, "task_not_found" => 404, _ => 422 };
                return Results.Json(new { code = result.Error, message = result.Error }, statusCode: statusCode);
            }

            db.AuditLogs.Add(new AuditLog
            {
                ActorNik = http.User.FindFirst("nik")?.Value, Action = "projects.task.reorder-checklist", Entity = "Project",
                EntityId = taskId.ToString(), IpAddress = http.Connection.RemoteIpAddress?.ToString(), CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync(ct);
            var projectId = await db.ProjectTasks.AsNoTracking().Where(t => t.Id == taskId).Select(t => (Guid?)t.ProjectId).FirstOrDefaultAsync(ct);
            if (projectId is { } pid)
            {
                try { await realtime.ToAllAsync(RealtimeEvents.ProjectChanged, pid); }
                catch (Exception) { /* advisory; clients also reload on navigation and reconnect */ }
            }
            return Results.Ok(result);
        }).RequirePermission("projects.write");

        ProjectLightChecklistEndpoints.Map(g);   // theme B2: the light checklist of a task

        return app;
    }
}
