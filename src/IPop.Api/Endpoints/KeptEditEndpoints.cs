using System.Security.Claims;
using IPop.Api.Rbac;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// <summary>
/// /api/onlyoffice/kept-edits: the edits that did not reach the NAS, for the people who made them. Someone else gets
/// 404, whoever they are. Downloading reads from the Document Server and never touches the NAS.
/// </summary>
public static class KeptEditEndpoints
{
    /// The Document Server stores the copy just after it got the answer to its callback.
    private static readonly TimeSpan CopyDelay = TimeSpan.FromMinutes(1);

    public static IEndpointRouteBuilder MapKeptEdits(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/onlyoffice/kept-edits").RequireAuthorization().RequirePermission("files.read");

        g.MapGet("/", async (HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var me = Me(http);
            var rows = await Mine(http, db).Where(k => k.ClosedAt == null).OrderByDescending(k => k.RefusedAt)
                .Select(k => new { Kept = k, People = k.Authors.Count, Mine = k.Authors.Where(a => a.UserId == me).Select(a => a.DownloadedAt).FirstOrDefault() }).Take(100).ToListAsync(ct);
            return Results.Ok(rows.Select(r => KeptEdits.ToDto(r.Kept, r.People, r.Mine)));
        });

        g.MapGet("/{id:guid}", async (Guid id, HttpContext http, IPopDbContext db, KeptEdits kept, OnlyOfficeCommands office, CancellationToken ct) =>
        {
            var row = await FindAsync(id, http, db, ct);
            if (row is null) return NotFound();
            if (row.ClosedAt is null)
                try { await LocateAsync(row, kept, office, ct); }
                catch (HttpRequestException) { /* it can't say now: the last known state */ }
            return Results.Ok(KeptEdits.ToDto(row, row.Authors.Count, row.Authors.Find(a => a.UserId == Me(http))?.DownloadedAt));
        });

        // Sent by the page when the whole file has arrived: starting a download is not having it.
        g.MapPost("/{id:guid}/downloaded", async (Guid id, HttpContext http, KeptEdits kept, CancellationToken ct) =>
            await kept.DownloadedAsync(id, Me(http), ct) > 0 ? Results.NoContent() : NotFound());

        g.MapGet("/{id:guid}/download", async (Guid id, HttpContext http, IPopDbContext db, KeptEdits kept, OnlyOfficeCommands office,
            ILoggerFactory loggers, CancellationToken ct) =>
        {
            var row = await FindAsync(id, http, db, ct);
            if (row is null) return NotFound();
            if (row.ClosedAt is not null) return Gone(row.State);
            try
            {
                var url = await LocateAsync(row, kept, office, ct);
                if (url is null) return row.State == KeptEditStates.Missing ? Gone(row.State) : NotReady();
                var copy = await office.OpenCopyAsync(url, ct);
                http.Response.RegisterForDispose(copy);
                db.AuditLogs.Add(new AuditLog
                {
                    ActorNik = http.User.FindFirst("nik")?.Value, Action = "files.onlyoffice_copy_download", Entity = "File",
                    EntityId = $"{row.Server}:{row.Path}", CreatedAt = DateTime.UtcNow,
                });
                await db.SaveChangesAsync(ct);
                http.Response.Headers.CacheControl = "private, no-store";
                // The copy is in the format the editor saves, which can differ from the original (.doc becomes .docx).
                var name = Path.GetFileNameWithoutExtension(FilePaths.NameOf(row.Path)) + Path.GetExtension(url.AbsolutePath);
                return Results.Stream(await copy.Content.ReadAsStreamAsync(ct), "application/octet-stream", name);
            }
            catch (HttpRequestException ex)
            {
                loggers.CreateLogger("KeptEdits").LogWarning("Kept copy {Id} could not be fetched: {Error}", row.Id, ChatLogText.Failure(ex));
                return Results.Json(new { code = "document_server_unavailable", message = "The document server is not answering. Your changes are still kept. Try again in a few minutes." }, statusCode: 503);
            }
        });
        return app;
    }

    private static Guid Me(HttpContext http) =>
        Guid.TryParse(http.User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? http.User.FindFirst("sub")?.Value, out var id) ? id : Guid.Empty;

    private static IQueryable<KeptEdit> Mine(HttpContext http, IPopDbContext db)
    {
        var me = Me(http);
        return db.KeptEdits.AsNoTracking().Where(k => k.Authors.Any(a => a.UserId == me));
    }

    private static Task<KeptEdit?> FindAsync(Guid id, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        Mine(http, db).Include(k => k.Authors).FirstOrDefaultAsync(k => k.Id == id, ct);

    /// Asks the Document Server for the copy and corrects the state when it knows better.
    private static async Task<Uri?> LocateAsync(KeptEdit row, KeptEdits kept, OnlyOfficeCommands office, CancellationToken ct)
    {
        var url = await office.FindCopyAsync(row.DocKey, ct);
        if (url is not null && row.State == KeptEditStates.Editing) await kept.ReadyAsync(row, ct);
        if (url is null && row.State == KeptEditStates.Available && DateTime.UtcNow - row.RefusedAt >= CopyDelay)
        {
            await kept.GoneAsync(row.Id, KeptEditStates.Missing, ct);
            row.State = KeptEditStates.Missing;
        }
        return url;
    }

    private static IResult NotFound() => Results.NotFound(new { code = "not_found", message = "There are no kept changes here for you." });
    private static IResult NotReady() => Results.Json(new { code = "copy_not_ready", message = "The document is still open. Your changes can be downloaded after everyone has closed it." }, statusCode: 409);
    private static IResult Gone(string state) => Results.Json(new
    {
        code = "copy_" + state,
        message = state switch
        {
            KeptEditStates.Saved => "Your changes were saved to the NAS later, so there is no separate copy any more.",
            KeptEditStates.Expired => "Your changes were kept for 30 days and have been removed.",
            _ => "This copy of your changes is no longer on the document server.",
        },
    }, statusCode: 410);
}
