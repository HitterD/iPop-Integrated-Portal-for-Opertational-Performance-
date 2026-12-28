using IPop.Application.Projects;
using IPop.Infrastructure.Persistence;

namespace IPop.Api.Endpoints;

/// "Save as template" Include list (theme D), mapped onto the /api/projects group so the NIK privacy filter and the read
/// permission apply. Members only: the preview names the project's columns, form and views.
internal static class ProjectTemplatePreviewEndpoints
{
    public static void Map(RouteGroupBuilder g)
    {
        // GET /api/projects/{id}/template-preview — what Save as template would copy (statuses, columns, automations, form, shared views)
        g.MapGet("/{id:guid}/template-preview", async (Guid id, HttpContext http, IProjectTemplateService templates, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await ProjectEndpoints.GetUserIdAsync(http, db);
            if (userId is null) return Results.Unauthorized();
            var r = await templates.PreviewAsync(userId.Value, id, ct);
            return r.Success ? Results.Ok(r.Value) : Results.Json(new { code = r.Error, message = r.Error },
                statusCode: r.Error == "forbidden" ? 403 : 404);
        });
    }
}
