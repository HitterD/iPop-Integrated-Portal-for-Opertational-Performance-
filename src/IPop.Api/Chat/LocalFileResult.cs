using IPop.Infrastructure.Chat;
using Microsoft.AspNetCore.Http.HttpResults;

namespace IPop.Api.Chat;

/// A stored file on this server's disk on its way to the browser. Its path ends in the sender's file name and a disk error quotes the
/// path, so the error is answered here and never reaches the framework's error log.
/// Declared as a nested result so ChatNikFilter still sees the framework file result inside (it refuses results it cannot look into).
internal sealed class LocalFileResult(IResult file, string path) : IResult, INestedHttpResult
{
    public IResult Result => file;

    public async Task ExecuteAsync(HttpContext http)
    {
        try { await file.ExecuteAsync(http); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && !http.RequestAborted.IsCancellationRequested)
        {
            http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("IPop.Chat.LocalFile")
                .LogWarning("Stored file {FileId} could not be sent: {Error}", ChatLogText.FileId(path), ChatLogText.Failure(ex));
            if (http.Response.HasStarted) { http.Abort(); return; }
            http.Response.Clear(); // drops the file headers, the long cache among them
            await Results.Json(new { code = "storage_unavailable", message = "The file can't be read right now. Try again in a moment." },
                statusCode: StatusCodes.Status503ServiceUnavailable).ExecuteAsync(http);
        }
    }
}
