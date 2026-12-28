using IPop.Application.Hub;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using static IPop.Api.Endpoints.HubEndpoints;

namespace IPop.Api.Endpoints;

/// /api/hub — people pickers, members (invite, leave, remove) and access requests from a shared link (BIGIS 68).
/// The gate is the only thing a non-member can read about a topic: who started it and how many people are in it.
public static class HubPeopleEndpoints
{
    public const string AccessRateLimitPolicy = "hub-access";

    public static IEndpointRouteBuilder MapHubPeople(this IEndpointRouteBuilder app)
    {
        var g = Group(app);

        // People and departments by name, with their department (no NIK or position — office rule).
        g.MapGet("/directory", (string? q, HttpContext http, IHubPeopleService svc, CancellationToken ct) =>
            Run(http, async me => Results.Ok(await svc.DirectoryAsync(me, q, ct))));

        // Kept for older cached clients: people only.
        g.MapGet("/people", (string? q, HttpContext http, IHubPeopleService svc, CancellationToken ct) =>
            Run(http, async me => Results.Ok((await svc.DirectoryAsync(me, q, ct)).People)));

        g.MapGet("/people/suggested", (HttpContext http, IHubPeopleService svc, CancellationToken ct) =>
            Run(http, async me => Results.Ok(await svc.SuggestedAsync(me, ct))));

        // Direct chats of mine → the other person's user id (avatars in "Share to Chat" by id, never by NIK).
        g.MapPost("/people/dm-recipients", (HubRoomIdsRequest req, HttpContext http, IHubPeopleService svc, CancellationToken ct) =>
            Run(http, async me => Results.Ok(await svc.DmRecipientsAsync(me, req.RoomIds ?? [], ct))));

        g.MapGet("/departments/{deptId:guid}/people", (Guid deptId, HttpContext http, IHubPeopleService svc, CancellationToken ct) =>
            Run(http, async _ => Results.Ok(await svc.DepartmentPeopleAsync(deptId, ct))));

        g.MapPost("/topics/{id:guid}/members", (Guid id, AddHubMembersRequest req, HttpContext http, IHubPeopleService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.AddMembersAsync(me, id, req, ct))));

        g.MapPost("/topics/{id:guid}/leave", (Guid id, HttpContext http, IHubPeopleService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.LeaveAsync(me, id, ct))));

        g.MapDelete("/topics/{id:guid}/members/{userId:guid}", (Guid id, Guid userId, HttpContext http, IHubPeopleService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.RemoveAsync(me, id, userId, ct))));

        g.MapGet("/topics/{id:guid}/gate", (Guid id, HttpContext http, IHubPeopleService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.GateAsync(me, id, ct)))).RequireRateLimiting(AccessRateLimitPolicy);

        g.MapPost("/topics/{id:guid}/access", (Guid id, HubAccessRequestBody req, HttpContext http, IHubPeopleService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.RequestAccessAsync(me, id, req, ct)))).RequireRateLimiting(AccessRateLimitPolicy);

        g.MapDelete("/topics/{id:guid}/access", (Guid id, HttpContext http, IHubPeopleService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.CancelRequestAsync(me, id, ct)))).RequireRateLimiting(AccessRateLimitPolicy);

        g.MapPost("/topics/{id:guid}/access/{requestId:guid}/let-in", (Guid id, Guid requestId, HttpContext http, IHubPeopleService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.LetInAsync(me, id, requestId, ct))));

        g.MapPost("/topics/{id:guid}/access/{requestId:guid}/decline", (Guid id, Guid requestId, HttpContext http, IHubPeopleService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.DeclineAsync(me, id, requestId, ct))));

        // Projects I can add tasks to ("Create task" on an action item, and Mark as solved).
        g.MapGet("/projects", (HttpContext http, IPopDbContext db, CancellationToken ct) => Run(http, async me =>
            Results.Ok(await (from m in db.ProjectMembers.AsNoTracking()
                              join p in db.Projects.AsNoTracking() on m.ProjectId equals p.Id
                              where m.UserId == me && p.IsActive && (m.Role == "owner" || m.Role == "manager" || m.Role == "member")
                              orderby p.Name
                              select new HubProjectOptionDto(p.Id, p.Name, p.Color)).Take(200).ToListAsync(ct))));

        return app;
    }
}
