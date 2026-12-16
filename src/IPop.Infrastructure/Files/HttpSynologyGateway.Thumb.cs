using IPop.Application.Files;

namespace IPop.Infrastructure.Files;

// The preview pane's first look at a picture or PDF (item 62, PR #39 review): DSM's own thumbnail, a small JPEG the NAS
// makes and caches, so selecting a row never moves the file itself.
public partial class HttpSynologyGateway
{
    /// <summary>A DSM thumbnail is a few tens of KB; anything bigger than this is not a thumbnail and is refused.</summary>
    internal const int MaxThumbBytes = 512 * 1024;

    public async Task<SynoThumb?> GetThumbAsync(string server, string sid, string path, CancellationToken ct)
    {
        var url = $"{BaseFor(server)}/webapi/entry.cgi?api=SYNO.FileStation.Thumb&version=2&method=get"
            + $"&path={Uri.EscapeDataString(path)}&size=medium&rotate=0&_sid={Uri.EscapeDataString(sid)}";
        using var res = await GetShortAsync(url, ct);
        var mime = res.Content.Headers.ContentType?.MediaType ?? "";
        if (mime.Contains("json"))
        {
            var json = await res.Content.ReadAsStringAsync(ct);
            var probe = System.Text.Json.JsonSerializer.Deserialize<ErrorProbe>(json, _jsonOpts);
            if (probe?.Error?.Code == 119) throw new SynoException("Session expired", 119, sessionExpired: true);
            return null;   // this file has no thumbnail on the NAS (not a picture, or DSM doesn't render that PDF)
        }
        if (!res.IsSuccessStatusCode || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
        if (res.Content.Headers.ContentLength is > MaxThumbBytes) return null;
        var bytes = await res.Content.ReadAsByteArrayAsync(ct);
        mime = mime.ToLowerInvariant();
        return bytes.Length is 0 or > MaxThumbBytes || mime is not ("image/jpeg" or "image/png" or "image/gif" or "image/webp")
            ? null : new SynoThumb(bytes, mime);
    }
}
