using IPop.Application.Files;
using IPop.Infrastructure.Files;

namespace IPop.Api.Endpoints;

/// <summary>
/// Paged folder listing (audit item 62, F-1 server side) with the short per-user cache (F-5) and the queued audit (F-3).
/// <c>GET /api/files/page?server&amp;path&amp;offset&amp;limit</c> answers <c>{ items, total, nextOffset, hasMore }</c>; the client keeps
/// asking from <c>nextOffset</c> while <c>hasMore</c>. <c>GET /api/files</c> still returns the whole folder for older callers.
/// </summary>
internal static class FilePageEndpoints
{
    internal const int DefaultLimit = 500;
    internal const int MaxLimit = 3000;

    public record PageResponse(IReadOnlyList<SynoItem> Items, int Total, int NextOffset, bool HasMore);

    public static void Map(RouteGroupBuilder g)
    {
        g.MapGet("/page", async (string? server, string? path, int? offset, int? limit, bool? fresh, HttpContext http, IFileAccessService svc, CancellationToken ct) =>
        {
            var userId = await FileEndpoints.UserIdAsync(http);
            if (userId is null) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(server)) return Results.BadRequest(new { code = "server_required" });
            var p = string.IsNullOrWhiteSpace(path) ? "/" : path.Trim();
            var from = Math.Max(0, offset ?? 0);
            var take = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
            try
            {
                var page = await ListAsync(FilesListCache.Shared, userId.Value, server, p, from, take, fresh == true, svc, ct);
                // One audit row per folder open, not one per page.
                if (from == 0) await FileEndpoints.QueueAudit(http, "files.list", $"{server}:{p}", ct);
                return Results.Ok(Shape(page, p));
            }
            catch (SynoException ex) when (ex.IsAuthFailure) { return FileErrors.Auth(ex); }
            catch (SynoException ex) { return FileErrors.Nas(ex); }
        });
    }

    /// <summary>The cached page when it is fresh, else the NAS's (and the cache keeps it unless a write overtook it).</summary>
    internal static async Task<SynoListPage> ListAsync(FilesListCache cache, Guid userId, string server, string path, int offset, int limit,
        bool fresh, IFileAccessService svc, CancellationToken ct)
    {
        if (!fresh && cache.TryGet(userId, server, path, offset, limit, out var hit)) return hit;
        var generation = cache.Generation;
        var page = await svc.ListFolderPageAsync(userId, server, path, offset, limit, ct);
        cache.Set(userId, server, path, offset, limit, page, generation);
        return page;
    }

    /// <summary>The page as the client gets it: no #recycle in a normal folder (the Recycle Bin has its own listing).</summary>
    internal static PageResponse Shape(SynoListPage page, string path)
    {
        var items = path.Contains("#recycle", StringComparison.OrdinalIgnoreCase)
            ? page.Items
            : page.Items.Where(x => !x.Name.Equals("#recycle", StringComparison.OrdinalIgnoreCase)).ToList();
        return new PageResponse(items, page.Total, page.NextOffset, page.HasMore);
    }

    /// <summary>
    /// After any write call by this person, even a failed one that may have changed part of the NAS: their cached
    /// listings go. Everyone else's are dropped by <see cref="FilesRealtime.PushAsync"/> on the success path.
    /// </summary>
    internal static async ValueTask<object?> InvalidateAfterWrite(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        try { return await next(ctx); }
        finally
        {
            var http = ctx.HttpContext;
            if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method) && ChangesTheNas(http.Request.Path)
                && IPop.Api.Auth.CurrentUser.IdFromToken(http.User) is { } id)
                FilesListCache.Shared.InvalidateUser(id);
        }
    }

    /// <summary>POSTs that only read or keep the person's own settings leave the cache alone.</summary>
    private static bool ChangesTheNas(PathString path) =>
        !(path.StartsWithSegments("/api/files/search") || path.StartsWithSegments("/api/files/status")
          || path.StartsWithSegments("/api/files/bulk-download") || path.StartsWithSegments("/api/files/prefs"));
}
