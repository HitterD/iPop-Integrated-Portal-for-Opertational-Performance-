using IPop.Application.Files;

namespace IPop.Infrastructure.Files;

// Conflict detection by listing the destination: it does not depend on how a given DSM build reports
// "exists" for copy/move (older builds skip the item without an error).
public sealed partial class FilePlacement
{
    /// <summary>The conflicts a move/copy/restore of <paramref name="paths"/> would run into, so the page can ask before anything happens.</summary>
    public Task<IReadOnlyList<PlacementConflict>> FindConflictsAsync(Guid userId, string server, IReadOnlyList<string> paths,
        string? destDir, bool move, bool restore, CancellationToken ct)
        => FindConflictsAsync(userId, server, BuildTargets(new PlaceSpec(paths, destDir, move, restore, [], [], [])), move, ct, hideNoOps: true);

    private async Task<IReadOnlyList<PlacementConflict>> FindConflictsAsync(Guid userId, string server, List<Target> targets, bool move, CancellationToken ct, bool hideNoOps = false)
    {
        var incoming = await ListByFolderAsync(userId, server, targets.Select(t => FilePaths.ParentOf(t.Src)), ct);
        var existing = await ListByFolderAsync(userId, server, targets.Select(t => t.DestDir), ct);
        var bins = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var found = new List<PlacementConflict>();
        foreach (var t in targets)
        {
            if (!existing[FilePaths.Normalize(t.DestDir)].TryGetValue(t.Name, out var there)) continue;
            incoming[FilePaths.ParentOf(t.Src)].TryGetValue(t.Name, out var arriving);
            var share = FilePaths.ShareOf(t.DestDir);
            if (!bins.TryGetValue(share, out var hasBin)) bins[share] = hasBin = await ConfirmRecycleBinAsync(userId, server, t.DestDir, ct);
            var keepName = FilePaths.UniqueName(t.Name, existing[FilePaths.Normalize(t.DestDir)].Keys, arriving?.IsDir ?? false);
            var conflict = new PlacementConflict(t.Src, t.Name, t.DestDir, there.Name, keepName,
                await SideAsync(userId, server, arriving, ct), await SideAsync(userId, server, there, ct), hasBin);
            if (!(hideNoOps && move && conflict.Self)) found.Add(conflict); // moving an item into its own folder changes nothing
        }
        return found;
    }

    private async Task<ConflictSide> SideAsync(Guid userId, string server, SynoItem? item, CancellationToken ct)
    {
        if (item is null) return new ConflictSide(false, 0, 0, null);
        int? count = item.IsDir ? (await ListOrEmptyAsync(userId, server, item.Path, ct)).Count : null;
        return new ConflictSide(item.IsDir, item.Size, item.Mtime, count);
    }

    private async Task<Dictionary<string, Dictionary<string, SynoItem>>> ListByFolderAsync(Guid userId, string server, IEnumerable<string> dirs, CancellationToken ct)
    {
        var map = new Dictionary<string, Dictionary<string, SynoItem>>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in dirs.Select(FilePaths.Normalize).Distinct(StringComparer.OrdinalIgnoreCase))
            map[dir] = (await ListOrEmptyAsync(userId, server, dir, ct))
                .GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        return map;
    }

    /// <summary>A folder that does not exist (DSM 408) is an empty answer: a restore target may be gone, and nothing can clash in it.</summary>
    private async Task<IReadOnlyList<SynoItem>> ListOrEmptyAsync(Guid userId, string server, string dir, CancellationToken ct)
    {
        try { return await files.ListFolderAsync(userId, server, dir, ct); }
        catch (SynoException ex) when (ex.Code == 408 && !ex.IsAuthFailure) { return []; }
    }

    /// <summary>
    /// Whether deleting in <paramref name="dir"/> really lands in the share's Recycle Bin. FileStation cannot say whether the
    /// bin is on, and a "#recycle" folder stays behind after it is switched off, so this proves it: it makes an empty
    /// throwaway folder, deletes it, and looks for it in "#recycle". Only a positive answer counts; any doubt is "no", and
    /// "no" never deletes anything.
    /// </summary>
    public async Task<bool> ConfirmRecycleBinAsync(Guid userId, string server, string dir, CancellationToken ct)
    {
        var probe = FilePaths.Combine(dir, $".ipop-bin-probe-{Guid.NewGuid():N}"[..21]);
        try
        {
            await files.EnsureFolderAsync(userId, server, probe, ct);
            await files.DeleteManyAsync(userId, server, [probe], ct);
            var mirror = FilePaths.BinPathOf(probe);
            if (!await ContainsAsync(userId, server, FilePaths.ParentOf(mirror), FilePaths.NameOf(mirror), ct)) return false;
            try { await files.DeleteManyAsync(userId, server, [mirror], CancellationToken.None); } // our own empty probe, now proven to be in the bin
            catch (SynoException ex) when (!ex.IsAuthFailure && ex.Failure == NasFailure.None) { /* an empty probe folder in the bin is harmless */ }
            return true;
        }
        catch (SynoException ex) when (!ex.IsAuthFailure && ex.Failure == NasFailure.None) { return false; } // cannot test here: not confirmed
        catch (NotSupportedException) { return false; }
    }
}

public sealed partial class FilePlacement
{
    /// <summary>
    /// Which of <paramref name="names"/> are already in <paramref name="destDir"/>: the upload check, where the
    /// incoming files exist only in the browser. <c>Path</c> and <c>Name</c> of each conflict are the name; the page fills in the incoming size and date.
    /// </summary>
    public async Task<IReadOnlyList<PlacementConflict>> FindNameConflictsAsync(Guid userId, string server, string destDir, IReadOnlyList<string> names, CancellationToken ct)
    {
        var dir = FilePaths.Normalize(destDir);
        if (dir == "/") throw new FilePlacementException("invalid_target", "Choose a folder inside a share.");
        var there = await ListOrEmptyAsync(userId, server, dir, ct);
        var byName = there.GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var hasBin = byName.Count > 0 && await ConfirmRecycleBinAsync(userId, server, dir, ct);
        var found = new List<PlacementConflict>();
        foreach (var raw in names)
        {
            var name = Path.GetFileName(raw);
            if (!byName.TryGetValue(name, out var item)) continue;
            found.Add(new PlacementConflict(raw, name, dir, item.Name, FilePaths.UniqueName(name, byName.Keys, false),
                new ConflictSide(false, 0, 0, null), await SideAsync(userId, server, item, ct), hasBin));
        }
        return found;
    }
}
