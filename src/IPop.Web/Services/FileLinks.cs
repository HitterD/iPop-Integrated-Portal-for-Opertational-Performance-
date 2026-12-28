using System.Net.Http.Json;
using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// <summary>
/// Short-lived signed URLs for Files downloads and previews (audit item 62, B-6): the browser fetches the file itself, so
/// it never passes through the WASM heap as a byte[] plus a base64 string. Same pattern as MediaStream.ViewFileAsync.
/// </summary>
public static class FileLinks
{
    /// <summary><c>Thumb</c>: DSM's small thumbnail of a picture or PDF for the preview pane (never the file; no audit row).</summary>
    public const string Download = "download", Inline = "inline", Preview = "preview", Thumb = "thumb";

    /// <summary><c>Url</c> is absolute; when it is null, <c>Message</c> says why in words the page can show.</summary>
    public sealed record Link(string? Url, string? Message, int Status);

    public sealed record Ticket(string Url, string Mime, DateTime ExpiresAt);
    private sealed record ErrorBody(string? Code, string? Message);

    public static async Task<Link> GetAsync(AuthState auth, HttpClient http, string server, string path, string kind, long size = 0, long mtime = 0,
        CancellationToken ct = default)
    {
        try
        {
            var res = await auth.SendAsync(HttpMethod.Post, "/api/files/download-ticket", new { server, path, kind, size, mtime }, ct);
            if (!res.IsSuccessStatusCode)
            {
                string? message = null;
                try { message = (await res.Content.ReadFromJsonAsync<ErrorBody>())?.Message; } catch { /* proxy page, empty body */ }
                return new Link(null, message, (int)res.StatusCode);
            }
            var t = await res.Content.ReadFromJsonAsync<Ticket>();
            return t?.Url is { Length: > 0 } u ? new Link(new Uri(http.BaseAddress!, u).ToString(), null, 200) : new Link(null, null, 200);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or System.Text.Json.JsonException)
        {
            return new Link(null, "Could not reach iPop. Check your connection and try again.", 0);
        }
    }

    /// <summary>Hands the URL to the browser's download manager (it names the file from Content-Disposition).</summary>
    public static async Task SaveAsync(IJSRuntime js, string url, string name)
    {
        var module = await js.InvokeAsync<IJSObjectReference>("import", FileState.FastModule);
        await module.InvokeVoidAsync("saveUrl", url, name);
    }
}
