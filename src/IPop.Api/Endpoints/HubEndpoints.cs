using System.Security.Claims;
using IPop.Api.Rbac;
using IPop.Application.Attachments;
using IPop.Application.Hub;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// /api/hub — The Hub, private cross-department topics (docs/superpowers/specs/2026-11-21-the-hub-design.md, BIGIS 68).
/// Only members can read or write a topic; the services check it on every call and answer 404 to anyone else.
/// Resolution: HubResolutionEndpoints. People, invites and access requests: HubPeopleEndpoints.
public static class HubEndpoints
{
    public static IEndpointRouteBuilder MapHub(this IEndpointRouteBuilder app)
    {
        var g = Group(app);

        g.MapGet("/topics", (string? filter, string? q, HttpContext http, IHubService svc, CancellationToken ct) =>
            Run(http, async me => Results.Ok(await svc.ListAsync(me, filter, q, ct))));

        g.MapPost("/topics", (CreateHubTopicRequest req, HttpContext http, IHubService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.CreateAsync(me, req, ct))));

        // ?peek=1: read without marking read (a background refresh, or the tab isn't being looked at).
        g.MapGet("/topics/{id:guid}", (Guid id, string? peek, HttpContext http, IHubService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.GetAsync(me, id, peek is not ("1" or "true"), ct))));

        g.MapPost("/topics/{id:guid}/read", (Guid id, HttpContext http, IHubService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.MarkReadAsync(me, id, ct))));

        g.MapPost("/topics/{id:guid}/posts", (Guid id, CreateHubPostRequest req, HttpContext http, IHubService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.PostAsync(me, id, req, ct))));

        g.MapPut("/topics/{id:guid}/posts/{postId:guid}", (Guid id, Guid postId, EditHubPostRequest req, HttpContext http, IHubService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.EditPostAsync(me, id, postId, req, ct))));

        g.MapDelete("/topics/{id:guid}/posts/{postId:guid}", (Guid id, Guid postId, HttpContext http, IHubService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.DeletePostAsync(me, id, postId, ct))));

        g.MapPost("/topics/{id:guid}/posts/{postId:guid}/noted", (Guid id, Guid postId, HttpContext http, IHubService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.NoteAsync(me, id, postId, ct))));

        g.MapPost("/topics/{id:guid}/posts/{postId:guid}/react", (Guid id, Guid postId, HubReactRequest req, HttpContext http, IHubService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.ReactAsync(me, id, postId, req.Emoji, ct))));

        // { postId } pins a reply as the answer; null (or the pinned one) unpins it. /best is the pre-BIGIS 68 name.
        foreach (var route in new[] { "/topics/{id:guid}/pin", "/topics/{id:guid}/best" })
            g.MapPost(route, (Guid id, HubPinRequest req, HttpContext http, IHubService svc, CancellationToken ct) =>
                Run(http, async me => From(await svc.PinAsync(me, id, req.PostId, ct))));

        g.MapPost("/topics/{id:guid}/asks/{askId:guid}/remind", (Guid id, Guid askId, HttpContext http, IHubService svc, CancellationToken ct) =>
            Run(http, async me => From(await svc.RemindAsync(me, id, askId, ct))));

        // A file for this topic, stored on the NAS. It is tied to a post when the post is sent with its id; until
        // then only its uploader can read it.
        g.MapPost("/topics/{id:guid}/files", (Guid id, HttpContext http, IHubService svc, IAttachmentStore store, CancellationToken ct) =>
            UploadAsync(http, store, async me => await svc.IsMemberAsync(me, id, ct), (me, fileId) => svc.LinkUploadAsync(me, id, fileId, ct), ct))
            .DisableAntiforgery().RequireRateLimiting(ChatEndpoints.UploadRateLimitPolicy)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxRequestBytes));

        // A file for a topic that doesn't exist yet (the New topic modal). Creating the topic adopts it.
        g.MapPost("/files", (HttpContext http, IAttachmentStore store, CancellationToken ct) =>
            UploadAsync(http, store, _ => Task.FromResult(true), null, ct))
            .DisableAntiforgery().RequireRateLimiting(ChatEndpoints.UploadRateLimitPolicy)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxRequestBytes));

        return app;
    }

    internal const long MaxRequestBytes = HubEvents.MaxFileBytes + 1024 * 1024;

    /// Never rounds down to the limit: 100.3 MB shows as 100.3, not "100 MB, over the 100 MB limit".
    public static string TooLarge(string name, long size) => $"{name} is {(Math.Ceiling(size / 1024d / 1024 * 10) / 10).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} MB, over the 100 MB limit.";

    private static async Task<IResult> UploadAsync(HttpContext http, IAttachmentStore store, Func<Guid, Task<bool>> allowed,
        Func<Guid, Guid, Task<HubResult<bool>>>? link, CancellationToken ct)
    {
        var me = await MeAsync(http);
        if (me is null) return Results.Unauthorized();
        if (!await allowed(me.Value)) return NotFound();
        if (http.Request.ContentLength > MaxRequestBytes)
            return Results.Json(new { code = "file_too_large", message = "That file is over the 100 MB limit." }, statusCode: 413);
        // The default form limit is below 100 MB; this lifts it for this request only (big parts spool to disk).
        http.Features.Set<IFormFeature>(new FormFeature(http.Request, new FormOptions { MultipartBodyLengthLimit = MaxRequestBytes }));
        IFormCollection form;
        try { form = await http.Request.ReadFormAsync(ct); }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            return Results.Json(new { code = "file_too_large", message = "That file is over the 100 MB limit." }, statusCode: 413);
        }
        if (form.Files.GetFile("file") is not { } file) return Results.Json(new { code = "file_required", message = "Pick a file." }, statusCode: 422);
        if (file.Length > HubEvents.MaxFileBytes)
            return Results.Json(new { code = "file_too_large", message = TooLarge(file.FileName, file.Length) }, statusCode: 422);
        // Never trust the browser's type: SVG/HTML-like files are refused, the stored type comes from the bytes.
        if (IPop.Infrastructure.Hub.HubFileTypes.IsBlocked(file.FileName, file.ContentType))
            return Results.Json(new { code = "blocked_type", message = $"{file.FileName} can't be shared here (web pages and SVG files can run code). Zip it or export it as PDF or PNG." }, statusCode: 422);
        var head = new byte[16];
        int read;
        await using (var peek = file.OpenReadStream()) read = await peek.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);
        var type = IPop.Infrastructure.Hub.HubFileTypes.Resolve(file.FileName, head.AsSpan(0, read));
        try
        {
            await using var stream = file.OpenReadStream();
            var stored = await store.PutAsync(AttachmentAreas.Hub, file.FileName, type, stream, me.Value, ct);
            if (link is not null) await link(me.Value, stored.Id);
            return Results.Ok(new HubUploadDto(stored.Id, stored.FileName, stored.ContentType, stored.Size, $"/api/attachments/{stored.Id}"));
        }
        catch (AttachmentRejectedException ex)
        {
            return Results.Json(new { code = ex.Code, message = ex.Code == "too_large" ? TooLarge(file.FileName, file.Length) : ex.Message }, statusCode: 422);
        }
        catch (IPop.Application.Files.SynoException ex)
        {
            return Results.Json(new { code = "synology_error", message = ex.Message }, statusCode: 502);
        }
    }

    internal static RouteGroupBuilder Group(IEndpointRouteBuilder app) =>
        app.MapGroup("/api/hub").RequireAuthorization().RequirePermission(HubEvents.Permission);

    internal static IResult From<T>(HubResult<T> r) => r.Success
        ? r.Message is { } note ? new WithNote(Results.Ok(r.Value), note) : Results.Ok(r.Value)
        : Results.Json(new { code = r.Error, message = r.Message }, statusCode: r.Error switch
        {
            "not_found" => 404,
            "forbidden" => 403,
            "rate_limited" => 429,
            "solved" or "conflict" => 409,
            _ => 400,
        });

    /// A success that also has something to say (e.g. "the task exists, but the PIC isn't in that project").
    private sealed class WithNote(IResult inner, string note) : IResult
    {
        public Task ExecuteAsync(HttpContext http)
        {
            http.Response.Headers["X-Hub-Note"] = Uri.EscapeDataString(note);
            return inner.ExecuteAsync(http);
        }
    }

    internal static IResult NotFound() => Results.Json(new { code = "not_found", message = "This topic isn't shared with you." }, statusCode: 404);

    internal static async Task<Guid?> MeAsync(HttpContext http)
    {
        var nik = http.User.FindFirst("nik")?.Value ?? http.User.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrEmpty(nik)) return null;
        var db = http.RequestServices.GetRequiredService<IPopDbContext>();
        return await db.Users.AsNoTracking().Where(u => u.Nik == nik && u.IsActive).Select(u => (Guid?)u.Id).FirstOrDefaultAsync();
    }

    internal static async Task<IResult> Run(HttpContext http, Func<Guid, Task<IResult>> body)
    {
        var me = await MeAsync(http);
        return me is null ? Results.Unauthorized() : await body(me.Value);
    }
}
