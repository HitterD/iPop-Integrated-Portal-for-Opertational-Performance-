using Microsoft.Extensions.Primitives;

namespace IPop.Api.Endpoints;

/// <summary>
/// ETag and Cache-Control for /api/files/download and /preview (audit item 62, F-7). The tag comes from the file's
/// modified time and size, which the page already has from the listing, so the answer needs no NAS call: the browser's
/// own cache revalidates with If-None-Match and a file that did not change is not sent again. Private: never shared.
/// </summary>
internal static class FileHttpCache
{
    /// <summary>A strong validator, or null when the caller did not say which version it means (no caching then).</summary>
    internal static string? ETag(long? mtime, long? size) =>
        mtime is > 0 ? $"\"{mtime.Value:x}-{size.GetValueOrDefault():x}\"" : null;

    /// <summary>Sets the cache headers; true when the browser's copy is still the file (the caller answers 304).</summary>
    internal static bool NotModified(HttpContext http, long? mtime, long? size)
    {
        if (ETag(mtime, size) is not { } etag) return false;
        var h = http.Response.Headers;
        h.ETag = etag;
        h.CacheControl = "private, max-age=0, must-revalidate";
        h.Vary = "Authorization";
        return Matches(http.Request.Headers.IfNoneMatch, etag);
    }

    internal static bool Matches(StringValues ifNoneMatch, string etag)
    {
        foreach (var raw in ifNoneMatch)
            foreach (var part in (raw ?? "").Split(','))
            {
                var v = part.Trim();
                if (v == "*" || v == etag || v == "W/" + etag) return true;
            }
        return false;
    }
}
