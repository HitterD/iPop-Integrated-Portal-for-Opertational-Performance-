using IPop.Application.Files;
using IPop.Application.Realtime;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Persistence;

namespace IPop.Api.Endpoints;

/// <summary>
/// Move, copy, restore and Recycle Bin routes of /api/files (audit item 62, B-4/B-5/B-9). Nothing here overwrites
/// by default: a name that is already taken answers 409 <c>file_exists</c> until the page says Replace or Keep both.
/// </summary>
public static class FilePlacementEndpoints
{
    public static RouteGroupBuilder MapFilePlacement(this RouteGroupBuilder g)
    {
        // What would clash? The page asks this first, shows the conflict dialog, and only then moves anything.
        g.MapPost("/conflicts", async (ConflictsRequest req, HttpContext http, FilePlacement placement, CancellationToken ct) =>
        {
            var userId = await FileEndpoints.UserIdAsync(http);
            if (userId is null) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(req.Server) || req.Paths is not { Length: > 0 })
                return Results.BadRequest(new { code = "invalid_request", message = "Server and paths are required." });
            // Names only: an upload, where the incoming files exist only in the browser.
            if (req.NamesOnly)
                return await Run(async () => Results.Ok(new { conflicts = await placement.FindNameConflictsAsync(userId.Value, req.Server.Trim(), req.DestDir ?? "", req.Paths, ct) }));
            return await Run(async () =>
                Results.Ok(new { conflicts = await placement.FindConflictsAsync(userId.Value, req.Server.Trim(), req.Paths, req.DestDir, req.Move, req.Restore, ct) }));
        });

        g.MapPost("/move", (PlaceRequest req, HttpContext http, FilePlacement placement, IPopDbContext db, IRealtime realtime, CancellationToken ct)
            => Place(req, move: true, restore: false, "files.move", http, placement, db, realtime, ct));

        g.MapPost("/copy", (PlaceRequest req, HttpContext http, FilePlacement placement, IPopDbContext db, IRealtime realtime, CancellationToken ct)
            => Place(req, move: false, restore: false, "files.copy", http, placement, db, realtime, ct));

        // "Put back": every item returns to the folder it was deleted from, not to the share root (B-5).
        g.MapPost("/recycle/restore", (PlaceRequest req, HttpContext http, FilePlacement placement, IPopDbContext db, IRealtime realtime, CancellationToken ct)
            => Place(req, move: true, restore: true, "files.recycle.restore", http, placement, db, realtime, ct));

        // Empty the Recycle Bin of ONE share (B-9): the bin is shared, so the page names the share and the count first.
        g.MapPost("/recycle/empty", async (EmptyBinRequest req, HttpContext http, FilePlacement placement, IPopDbContext db, IRealtime realtime, CancellationToken ct) =>
        {
            var userId = await FileEndpoints.UserIdAsync(http);
            if (userId is null) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(req.Server)) return Results.BadRequest(new { code = "server_required" });
            if (string.IsNullOrWhiteSpace(req.Share))
                return Results.BadRequest(new { code = "share_required", message = "Choose the share whose Recycle Bin to empty." });
            return await Run(async () =>
            {
                var server = req.Server.Trim();
                var r = await placement.EmptyBinAsync(userId.Value, server, req.Share, req.Paths, ct);
                var bin = FilePaths.Combine("/" + req.Share.Trim().Trim('/'), FilePaths.Recycle);
                await FileEndpoints.Audit(http, db, "files.recycle.empty", $"{server}:{bin} deleted={r.Deleted} failed={r.Failed}", ct);
                await FilesRealtime.PushAsync(realtime, server, [bin]);
                // Report a partial failure instead of a false "emptied".
                if (r.Failed > 0)
                    return Results.Json(new { code = "recycle_partial", message = $"{r.Failed} item(s) could not be deleted. Check that you may delete in this share.", deleted = r.Deleted, failed = r.Failed }, statusCode: 502);
                return Results.Ok(new { deleted = r.Deleted });
            });
        });

        return g;
    }

    private static async Task<IResult> Place(PlaceRequest req, bool move, bool restore, string action, HttpContext http,
        FilePlacement placement, IPopDbContext db, IRealtime realtime, CancellationToken ct)
    {
        var userId = await FileEndpoints.UserIdAsync(http);
        if (userId is null) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(req.Server) || req.Paths is not { Length: > 0 } || (!restore && string.IsNullOrWhiteSpace(req.DestDir)))
            return Results.BadRequest(new { code = "invalid_request", message = "Server, paths, and destination directory are required." });

        var server = req.Server.Trim();
        // An old client's overwrite=true means "replace what clashes": it still goes through the Recycle Bin.
        var replace = req.Overwrite == true ? req.Paths : req.Replace ?? [];
        var spec = new PlaceSpec(req.Paths, req.DestDir, move, restore, replace.ToHashSet(StringComparer.Ordinal),
            (req.KeepBoth ?? []).ToHashSet(StringComparer.Ordinal), req.CleanupEmpty ?? [],
            (req.ReplaceWithoutBin ?? []).ToHashSet(StringComparer.Ordinal));
        return await Run(async () =>
        {
            var r = await placement.PlaceAsync(userId.Value, server, spec, ct);
            await FileEndpoints.Audit(http, db, action,
                $"{server}:{string.Join(",", req.Paths)} -> {(restore ? "original folders" : req.DestDir!.Trim())} replaced={r.Replaced} kept={r.KeptBoth} skipped={r.Skipped}", ct);
            // Where things left, and wherever they landed (a restore lands in each item's original folder).
            IEnumerable<string?> landed = restore ? req.Paths.Select(p => FilePaths.RestoreDir(p)).ToList() : [FilePaths.Normalize(req.DestDir!)];
            await FilesRealtime.PushAsync(realtime, server, req.Paths.Select(FilesRealtime.ParentDir).Concat(landed).Concat((req.CleanupEmpty ?? []).Select(FilesRealtime.ParentDir)));
            return Results.Ok(new { placed = r.Placed, replaced = r.Replaced, keptBoth = r.KeptBoth, skipped = r.Skipped, recycleBin = r.UsedRecycleBin });
        });
    }

    /// <summary>Runs a NAS call and maps its failures the way every /api/files route does, plus the conflict answers.</summary>
    private static async Task<IResult> Run(Func<Task<IResult>> call)
    {
        try { return await call(); }
        catch (FileConflictException ex) { return Exists(ex.Names.ToArray()); }
        catch (FilePlacementException ex) { return Refused(ex); }
        catch (SynoException ex) when (ex.IsAuthFailure) { return FileErrors.Auth(ex); }
        catch (SynoException ex) { return FileErrors.Nas(ex); }
    }

    /// <summary>409: the name is already taken and nobody said Replace or Keep both.</summary>
    public static IResult Exists(params string[] names) =>
        Results.Json(new { code = "file_exists", message = names.Length == 1 ? $"\"{names[0]}\" already exists here." : $"{names.Length} items already exist here.", names }, statusCode: 409);

    public static IResult Refused(FilePlacementException ex) =>
        Results.Json(new { code = ex.Code, message = ex.Message }, statusCode: ex.Status);

    /// <summary><c>Move</c>/<c>Restore</c> say what the page is about to do; <c>DestDir</c> is ignored for a restore. <c>NamesOnly</c>: <c>Paths</c> are file names to look for in <c>DestDir</c> (upload).</summary>
    public record ConflictsRequest(string Server, string[] Paths, string? DestDir, bool Move = true, bool Restore = false, bool NamesOnly = false);
    /// <summary>
    /// <c>Replace</c> / <c>KeepBoth</c>: source paths the user decided on. <c>CleanupEmpty</c>: source folders merged into an
    /// existing one, removed after a move once empty. <c>Overwrite</c> is the old flag (true = replace every clash).
    /// </summary>
    public record PlaceRequest(string Server, string[] Paths, string? DestDir, bool? Overwrite = null,
        string[]? Replace = null, string[]? KeepBoth = null, string[]? CleanupEmpty = null, string[]? ReplaceWithoutBin = null);
    public record EmptyBinRequest(string Server, string? Share, string[]? Paths = null);
}
