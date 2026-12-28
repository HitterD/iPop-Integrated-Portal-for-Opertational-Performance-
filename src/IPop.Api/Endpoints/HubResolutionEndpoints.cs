using IPop.Application.Hub;
using static IPop.Api.Endpoints.HubEndpoints;

namespace IPop.Api.Endpoints;

/// /api/hub/topics/{id}/resolution — the resolution pinned at the top of a topic (BIGIS 68), Mark as solved, Undo
/// and Reopen. Members only; the service answers 404 to anyone else.
public static class HubResolutionEndpoints
{
    public static IEndpointRouteBuilder MapHubResolution(this IEndpointRouteBuilder app)
    {
        var g = Group(app);

        g.MapPost("/topics/{id:guid}/resolution", (Guid id, HubPointRequest req, HttpContext http, IHubResolutionService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.AddPointAsync(me, id, req, ct))));

        g.MapPut("/topics/{id:guid}/resolution/{pointId:guid}", (Guid id, Guid pointId, HubPointRequest req, HttpContext http, IHubResolutionService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.EditPointAsync(me, id, pointId, req, ct))));

        g.MapDelete("/topics/{id:guid}/resolution/{pointId:guid}", (Guid id, Guid pointId, HttpContext http, IHubResolutionService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.RemovePointAsync(me, id, pointId, ct))));

        g.MapPost("/topics/{id:guid}/resolution/history/{changeId:guid}/restore", (Guid id, Guid changeId, HttpContext http, IHubResolutionService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.RestoreAsync(me, id, changeId, ct))));

        // ?editing=0 when the editor closes; the Web renews it every few seconds while the box is open.
        g.MapPost("/topics/{id:guid}/resolution/{pointId:guid}/editing", (Guid id, Guid pointId, string? editing, HttpContext http, IHubResolutionService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.EditingAsync(me, id, pointId, editing is not ("0" or "false"), ct))));

        g.MapPost("/topics/{id:guid}/resolution/{pointId:guid}/task", (Guid id, Guid pointId, HubTaskRequest req, HttpContext http, IHubResolutionService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.CreateTaskAsync(me, id, pointId, req.ProjectId, ct))));

        g.MapPost("/topics/{id:guid}/agree", (Guid id, string? on, HttpContext http, IHubResolutionService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.AgreeAsync(me, id, on is not ("0" or "false"), ct))));

        g.MapPost("/topics/{id:guid}/solve", (Guid id, HubSolveRequest req, HttpContext http, IHubResolutionService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.SolveAsync(me, id, req, ct))));

        g.MapPost("/topics/{id:guid}/solve/undo", (Guid id, HttpContext http, IHubResolutionService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.UndoSolveAsync(me, id, ct))));

        g.MapPost("/topics/{id:guid}/reopen", (Guid id, HubReopenRequest req, HttpContext http, IHubResolutionService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.ReopenAsync(me, id, req, ct))));

        return app;
    }
}
