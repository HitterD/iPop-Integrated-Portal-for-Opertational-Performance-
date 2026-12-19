using System.Net.Http.Headers;
using System.Security.Cryptography;
using IPop.Api.Rbac;
using IPop.Application.Documents;
using IPop.Application.Files;
using IPop.Infrastructure.Documents;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// <summary>
/// Downloads and previews that the browser fetches itself (audit item 62, B-6). The page used to pull the whole file into
/// WASM memory, turn it into base64 and hand it back to JavaScript: about three copies of a 300 MB file in the tab.
/// Now it asks for a short-lived signed URL (access is checked with its token, the NAS credential is the person's own) and
/// the browser's own download manager or viewer reads <c>/api/files/get/{ticket}/{name}</c> directly, the same pattern as
/// <c>/api/media/view-ticket</c>. Kinds: <c>download</c> (attachment, any file), <c>inline</c> (pictures and PDF shown in
/// place), <c>preview</c> (Word/PowerPoint as PDF, from the same converted-and-cached file <see cref="FilePreviewEndpoint"/> serves)
/// and <c>thumb</c> (DSM's small thumbnail of a picture or PDF for the preview pane, never the file; no audit row).
/// </summary>
public static class FileTicketEndpoints
{
    private const string Purpose = "IPop.Files.Direct";
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public record TicketRequest(string Server, string Path, string? Kind, long? Size, long? Mtime);
    public record TicketResponse(string Url, string Mime, DateTime ExpiresAt);

    /// What a ticket opens. Size and mtime come from the listing the page holds; they key the ETag and the converted-PDF cache.
    internal sealed record Grant(char Kind, Guid UserId, string Server, string Path, long Size, long Mtime);

    public static IEndpointRouteBuilder MapFileTickets(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/files").RequireAuthorization().RequirePermission("files.read");
        g.AddEndpointFilter(FileErrors.TransportFilter);

        g.MapPost("/download-ticket", async (TicketRequest req, HttpContext http, IFileAccessService svc, PreviewCache previews, IWordDocumentService word,
            IPresentationService slides, ISpreadsheetService sheets, IDataProtectionProvider dp, CancellationToken ct) =>
        {
            var userId = await FileEndpoints.UserIdAsync(http);
            if (userId is null) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(req.Server) || string.IsNullOrWhiteSpace(req.Path))
                return Results.BadRequest(new { code = "server_and_path_required" });
            var path = req.Path.Trim();
            var name = System.IO.Path.GetFileName(path.TrimEnd('/'));
            if (name.Length == 0) return Results.BadRequest(new { code = "path_required" });
            var kind = (req.Kind ?? "download").ToLowerInvariant() switch { "download" => 'd', "inline" => 'i', "preview" => 'p', "thumb" => 't', _ => '\0' };
            if (kind == '\0') return Results.BadRequest(new { code = "invalid_kind" });

            var mime = kind switch
            {
                'd' => "application/octet-stream",
                'i' => InlineMime(name),
                't' => ThumbMime(name),
                _ => IsConvertible(name) ? "application/pdf" : null,
            };
            if (mime is null)
                return Results.Json(new { code = "not_viewable", message = "This kind of file can't be previewed here. Download it instead." }, statusCode: 415);

            var grant = new Grant(kind, userId.Value, req.Server.Trim(), path, Math.Max(0, req.Size ?? 0), Math.Max(0, req.Mtime ?? 0));
            if (kind == 'p')
            {
                // Render now (a cache hit when it was seen before), so a document that cannot be rendered, is too large or
                // finds the converter busy says so here, with its message, instead of showing a broken viewer.
                var rendered = await FilePreviewEndpoint.RenderAsync(grant.UserId, grant.Server, grant.Path, svc, previews, word, slides, sheets, _ => Task.CompletedTask, ct);
                if (rendered is not FileStreamHttpResult ok) return rendered;
                await ok.FileStream.DisposeAsync();
            }

            // 't' is the preview pane's thumbnail of a picture or PDF, shown because a row was selected. It is DSM's own small
            // thumbnail, never the file (see ServeThumbAsync), so like the listing itself it writes no audit row. Quick Look,
            // "Show first page" and downloads are audited as before.
            if (kind != 't')
                await FileEndpoints.QueueAudit(http, kind == 'd' ? "files.download" : "files.preview", $"{grant.Server}:{grant.Path}", ct);
            var ticket = Protect(dp, grant);
            return Results.Ok(new TicketResponse($"/api/files/get/{ticket}/{Uri.EscapeDataString(SafeName(kind == 'p' ? PdfName(name) : name))}",
                mime, DateTime.UtcNow.Add(Lifetime)));
        });

        // "Download as zip": the API builds the zip now (errors come back as messages) and the browser fetches it once.
        g.MapPost("/bulk-download-ticket", async (FileEndpoints.BulkDownloadRequest req, HttpContext http, IFileAccessService svc, BulkZipStore store,
            IDataProtectionProvider dp, CancellationToken ct) =>
        {
            var userId = await FileEndpoints.UserIdAsync(http);
            if (userId is null) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(req.Server) || req.Paths is not { Length: > 0 })
                return Results.BadRequest(new { code = "invalid_request", message = "Server and paths are required." });
            var server = req.Server.Trim();
            // One build per person, a few on the whole API, and a disk budget: parallel 500 MB builds must not fill the disk.
            using var slot = store.TryBegin(userId.Value, out var why);
            if (slot is null) return FileBulkZip.Refusal(why);
            var (error, zipPath, added) = await FileBulkZip.BuildToFileAsync(svc, userId.Value, server, req.Paths, ct);
            if (error is not null) return error;
            var name = $"ipop_{server}_{DateTime.UtcNow:yyyyMMdd-HHmm}.zip";
            var id = store.Add(userId.Value, zipPath!, name);
            await FileEndpoints.QueueAudit(http, "files.bulk-download", $"{server}:{added} items", ct);
            var ticket = Protect(dp, new Grant('z', userId.Value, "", id, 0, 0));
            return Results.Ok(new TicketResponse($"/api/files/get/{ticket}/{Uri.EscapeDataString(name)}", "application/zip", DateTime.UtcNow.Add(BulkZipStore.Lifetime)));
        });

        app.MapMethods("/api/files/get/{t}/{name}", ["GET", "HEAD"], async (string t, string name, HttpContext http, IPopDbContext db,
            IFileAccessService svc, PreviewCache previews, IWordDocumentService word, IPresentationService slides, ISpreadsheetService sheets,
            BulkZipStore zips, IDataProtectionProvider dp, CancellationToken ct) =>
        {
            if (Unprotect(dp, t) is not { } grant) return Results.Unauthorized();
            if (!await TicketUserAllowedAsync(db, grant.UserId, ct)) return Results.Unauthorized();

            if (grant.Kind == 'z')
            {
                http.Response.Headers["X-Content-Type-Options"] = "nosniff";
                http.Response.Headers["Referrer-Policy"] = "no-referrer";
                // A download manager or link scanner may send HEAD first: answer it without using up the zip.
                if (HttpMethods.IsHead(http.Request.Method))
                {
                    if (zips.Peek(grant.UserId, grant.Path) is not var (peekName, peekBytes)) return Results.Json(new { code = "gone", message = "This download is no longer available. Start it again." }, statusCode: 410);
                    http.Response.Headers.ContentDisposition = Disposition("attachment", peekName);
                    http.Response.ContentType = "application/zip";
                    http.Response.ContentLength = peekBytes;
                    return Results.Ok();
                }
                if (zips.Take(grant.UserId, grant.Path) is not var (zip, zipName)) return Results.Json(new { code = "gone", message = "This download is no longer available. Start it again." }, statusCode: 410);
                http.Response.Headers.ContentDisposition = Disposition("attachment", zipName);
                return Results.File(zip, "application/zip");
            }

            var fileName = System.IO.Path.GetFileName(grant.Path.TrimEnd('/'));
            var mime = grant.Kind switch { 'd' => "application/octet-stream", 'i' => InlineMime(fileName) ?? "application/octet-stream", _ => "application/pdf" };
            var h = http.Response.Headers;
            h["X-Content-Type-Options"] = "nosniff";
            h["Referrer-Policy"] = "no-referrer";
            // Pictures and PDFs only ever run inside the browser's own viewer; nothing from a file may run as page script.
            if (grant.Kind == 'i' && mime != "application/pdf") h["Content-Security-Policy"] = "sandbox; default-src 'none'; style-src 'unsafe-inline'";
            h.ContentDisposition = Disposition(grant.Kind == 'd' ? "attachment" : "inline", grant.Kind == 'p' ? PdfName(fileName) : fileName);
            if (FileHttpCache.NotModified(http, grant.Mtime, grant.Size)) return Results.StatusCode(StatusCodes.Status304NotModified);

            try
            {
                if (grant.Kind == 't') return await ServeThumbAsync(svc, grant, http, ct);
                if (grant.Kind == 'p')
                {
                    var rendered = await FilePreviewEndpoint.RenderAsync(grant.UserId, grant.Server, grant.Path, svc, previews, word, slides, sheets, _ => Task.CompletedTask, ct);
                    // Shown in the viewer, not saved: the endpoint's own result is an attachment, so only its file is used.
                    return rendered is FileStreamHttpResult pdf ? Results.File(pdf.FileStream, "application/pdf") : rendered;
                }
                var stream = await svc.DownloadAsync(grant.UserId, grant.Server, grant.Path, ct);
                // Ranges only for downloads (a resumed save). A viewer that asks for later chunks after the ticket has
                // expired would break mid-document, so pictures and PDFs are sent whole while the ticket is valid
                // (the same rule as /api/media/view).
                return Results.File(stream, mime, enableRangeProcessing: grant.Kind == 'd' && stream.CanSeek);
            }
            catch (SynoException ex) when (ex.IsAuthFailure) { return FileErrors.Auth(ex); }
            catch (SynoException ex) { return FileErrors.Nas(ex); }
        }).AllowAnonymous().AddEndpointFilter(FileErrors.TransportFilter);   // a NAS timeout is a 502, not a bare 500

        return app;
    }

    // ── Names and headers ────────────────────────────────────────────────────

    /// <summary>
    /// Content-Disposition for any file name: an ASCII <c>filename</c> for old clients plus <c>filename*=UTF-8''…</c> (RFC 6266),
    /// so "Laporan Bulan Mei – ñ 報告.pdf" saves under its real name.
    /// </summary>
    internal static string Disposition(string type, string fileName)
    {
        var safe = SafeName(fileName);
        var ascii = new string(safe.Select(c => c is >= ' ' and < '\u007f' && c is not ('"' or '\\' or '%') ? c : '_').ToArray());
        return new ContentDispositionHeaderValue(type) { FileName = "\"" + ascii + "\"", FileNameStar = safe }.ToString();
    }

    /// <summary>The last URL segment and header name: no separators or control characters, bounded in length.</summary>
    internal static string SafeName(string? fileName) => MediaStreamEndpoints.SafeName(fileName ?? "");

    private static string PdfName(string name) => System.IO.Path.GetFileNameWithoutExtension(name) + ".pdf";

    /// Word and PowerPoint (the types FilePreviewEndpoint turns into PDF). Spreadsheets are read by the viewer itself.
    internal static bool IsConvertible(string name) =>
        System.IO.Path.GetExtension(name).ToLowerInvariant() is ".docx" or ".doc" or ".rtf" or ".odt" or ".pptx";

    /// <summary>Types the browser may show in place without running them. SVG is served sandboxed and only inside an img.</summary>
    internal static string? InlineMime(string name) => System.IO.Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".svg" => "image/svg+xml",
        _ => null,
    };

    /// <summary>
    /// Files the preview pane may ask a thumbnail of: pictures and PDF only. The type comes from the server's own reading of
    /// the path; nothing the client sends (size, mime) is used.
    /// </summary>
    internal static string? ThumbMime(string name) =>
        System.IO.Path.GetExtension(name).ToLowerInvariant() is ".pdf" or ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".heic" or ".tif" or ".tiff"
            ? "image/jpeg" : null;

    /// <summary>
    /// A "thumb" ticket returns DSM's thumbnail (a small image the NAS makes; at most 512 KB) and never the original file.
    /// No thumbnail on the NAS: 404, and the pane shows the type icon instead.
    /// </summary>
    internal static async Task<IResult> ServeThumbAsync(IFileAccessService svc, Grant grant, HttpContext http, CancellationToken ct)
    {
        if (ThumbMime(grant.Path) is null) return Results.NotFound(new { code = "no_thumbnail" });
        var thumb = await svc.ThumbAsync(grant.UserId, grant.Server, grant.Path, ct);
        if (thumb is null) return Results.NotFound(new { code = "no_thumbnail" });
        http.Response.Headers.ContentDisposition = "inline";
        http.Response.Headers["Content-Security-Policy"] = "sandbox; default-src 'none'";
        return Results.File(thumb.Bytes, thumb.Mime);
    }

    // ── Tickets ──────────────────────────────────────────────────────────────

    private static ITimeLimitedDataProtector Protector(IDataProtectionProvider dp) => dp.CreateProtector(Purpose).ToTimeLimitedDataProtector();

    internal static string Protect(IDataProtectionProvider dp, Grant g) =>
        Protector(dp).Protect(string.Join('\n', g.Kind, g.UserId.ToString("N"), g.Server, g.Size, g.Mtime, g.Path), Lifetime);

    internal static Grant? Unprotect(IDataProtectionProvider dp, string? ticket)
    {
        if (string.IsNullOrEmpty(ticket)) return null;
        try
        {
            var p = Protector(dp).Unprotect(ticket).Split('\n', 6);
            if (p.Length != 6 || p[0].Length != 1 || p[0][0] is not ('d' or 'i' or 'p' or 't' or 'z') || !Guid.TryParseExact(p[1], "N", out var uid)
                || !long.TryParse(p[3], out var size) || !long.TryParse(p[4], out var mtime)) return null;
            return new Grant(p[0][0], uid, p[2], p[5], size, mtime);
        }
        catch (CryptographicException) { return null; }
    }

    /// The ticket's user may still read: active and not admin-locked (a wrong-password lock keeps signed-in work going).
    internal static async Task<bool> TicketUserAllowedAsync(IPopDbContext db, Guid userId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.IsActive, u.LockedUntil }).FirstOrDefaultAsync(ct);
        return user is not null && IPop.Infrastructure.Auth.AccessTokenGuard.AccountUsable(user.IsActive, user.LockedUntil, DateTime.UtcNow);
    }
}
