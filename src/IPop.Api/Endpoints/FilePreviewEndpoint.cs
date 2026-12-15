using IPop.Application.Documents;
using IPop.Application.Files;
using IPop.Infrastructure.Documents;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Persistence;

namespace IPop.Api.Endpoints;

/// <summary>
/// GET /api/files/preview: the server-rendered Quick Look of Office files. Word and PowerPoint come back as PDF
/// (DevExpress Office File API, in-process), legacy .xls as .xlsx so the same fixed spreadsheet viewer shows it.
/// Results are cached on disk by server + path + mtime + size (<see cref="PreviewCache"/>); the user's own NAS
/// session is asked for the file's size and mtime on every call, so a cache hit never skips the access check.
/// </summary>
internal static class FilePreviewEndpoint
{
    private const string XlsxMime = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    internal static RouteGroupBuilder MapPreview(this RouteGroupBuilder g)
    {
        g.MapGet("/preview", async (string server, string path, HttpContext http, IFileAccessService svc, IPopDbContext db, PreviewCache cache,
            IWordDocumentService word, IPresentationService slides, ISpreadsheetService sheets, CancellationToken ct) =>
        {
            var userId = await FileEndpoints.UserIdAsync(http);
            if (userId is null) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(path)) return Results.BadRequest(new { code = "path_required" });
            var clean = path.Trim();
            var ext = Path.GetExtension(clean).ToLowerInvariant();
            if (ext == ".ppt")
                return Results.BadRequest(new { code = "unsupported", message = "PowerPoint 97-2003 (.ppt) files can't be previewed here. Use Open full view or Download." });
            if (ext is not (".docx" or ".doc" or ".rtf" or ".odt" or ".pptx" or ".xls"))
                return Results.BadRequest(new { code = "unsupported", message = "Only Word, PowerPoint (.pptx) and Excel (.xls) files can be previewed this way." });
            try
            {
                var info = await svc.GetFileInfoAsync(userId.Value, server, clean, ct);   // also proves the user may read it
                await FileEndpoints.Audit(http, db, "files.preview", $"{server}:{clean}", ct);

                var toXlsx = ext == ".xls";
                var key = PreviewCache.Key(server, clean, info.Mtime, info.Size, toXlsx ? "xlsx" : "pdf");
                string file;
                try
                {
                    file = await cache.GetAsync(key, toXlsx ? ".xlsx" : ".pdf", async c =>
                    {
                        await using var src = await svc.DownloadAsync(userId.Value, server, clean, c);
                        using var buffer = new MemoryStream();
                        await src.CopyToAsync(buffer, c);
                        buffer.Position = 0;
                        try
                        {
                            if (toXlsx) return await sheets.ConvertToXlsxAsync(buffer, clean, c);
                            var pdf = ext == ".pptx" ? await slides.ConvertToPdfAsync(buffer, c) : await word.ConvertToPdfAsync(buffer, c);
                            return PdfTitle.Set(pdf, Path.GetFileName(clean));
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException) { throw new ConversionFailed(ex); }
                    }, ct);
                }
                catch (ConversionFailed)
                {
                    return Results.Json(new { code = "conversion_failed", message = "This document couldn't be rendered for preview. Download it to open locally." }, statusCode: 500);
                }
                var name = Path.GetFileNameWithoutExtension(clean) + (toXlsx ? ".xlsx" : ".pdf");
                return Results.File(PreviewCache.Open(file), toXlsx ? XlsxMime : "application/pdf", name);
            }
            catch (SynoException ex) when (ex.IsAuthFailure) { return FileErrors.Auth(ex); }
            catch (SynoException ex) { return FileErrors.Nas(ex); }
        });
        return g;
    }

    private sealed class ConversionFailed(Exception inner) : Exception("Preview conversion failed", inner);
}
