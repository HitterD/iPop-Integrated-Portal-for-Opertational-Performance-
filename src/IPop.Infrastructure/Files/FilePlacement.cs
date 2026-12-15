using IPop.Application.Files;

namespace IPop.Infrastructure.Files;

/// <summary>
/// Move, copy, restore and upload without silent overwrite (audit item 62, B-4/B-5). A name that is already
/// taken is never overwritten unless the caller says so: "Replace" first moves the old item into the share's
/// Recycle Bin (when the share has one), "Keep both" picks "name (2).ext". Works on the user's own NAS session.
/// </summary>
public sealed partial class FilePlacement(IFileAccessService files)
{
    private readonly record struct Target(string Src, string Name, string DestDir);

    /// <summary>Items per DSM call when emptying a bin; one huge request would outlive the browser's 90 s limit.</summary>
    internal const int DeleteBatch = 25;

    public async Task<PlaceResult> PlaceAsync(Guid userId, string server, PlaceSpec spec, CancellationToken ct)
    {
        var targets = BuildTargets(spec);
        var conflicts = await FindConflictsAsync(userId, server, targets, spec.Move, ct);
        var byPath = conflicts.ToDictionary(c => c.Path, StringComparer.Ordinal);

        var unresolved = conflicts.Where(c => !spec.Replace.Contains(c.Path) && !spec.KeepBoth.Contains(c.Path)
            && !(spec.Move && c.Self)).Select(c => c.Name).ToList();
        if (unresolved.Count > 0) throw new FileConflictException(unresolved);

        var plain = new List<Target>();
        var replace = new List<(Target T, PlacementConflict C)>();
        var keep = new List<(Target T, PlacementConflict C)>();
        var skipped = 0;
        foreach (var t in targets)
        {
            if (!byPath.TryGetValue(t.Src, out var c)) { plain.Add(t); continue; }
            if (spec.Move && c.Self) { skipped++; continue; } // moving a file onto itself is nothing to do
            // Replacing an item with itself (a copy into its own folder) would delete the source: keep both instead.
            var replaceChosen = spec.Replace.Contains(t.Src) && !c.Self;
            if (replaceChosen && c.Incoming.IsDir && c.Existing.IsDir)
                throw new FilePlacementException("merge_required", "A folder is merged file by file: ask about each file in it instead.");
            (replaceChosen ? replace : keep).Add((t, c));
        }

        foreach (var dir in targets.Select(t => t.DestDir).Distinct(StringComparer.OrdinalIgnoreCase))
            if (spec.Restore) await files.EnsureFolderAsync(userId, server, dir, ct); // parents may be gone since the delete

        foreach (var g in plain.GroupBy(t => t.DestDir, StringComparer.OrdinalIgnoreCase))
            await files.CopyMoveAndWaitAsync(userId, server, g.Select(t => t.Src).ToList(), g.Key, spec.Move, overwrite: false, ct);

        var usedBin = false;
        foreach (var (t, c) in replace)
        {
            var existing = FilePaths.Combine(t.DestDir, c.ExistingName);
            if (c.RecycleBin || c.Incoming.IsDir != c.Existing.IsDir)
            {
                await files.DeleteManyAsync(userId, server, [existing], ct); // lands in #recycle on a share that has one
                await files.CopyMoveAndWaitAsync(userId, server, [t.Src], t.DestDir, spec.Move, overwrite: false, ct);
                usedBin |= c.RecycleBin;
            }
            else
            {
                await files.CopyMoveAndWaitAsync(userId, server, [t.Src], t.DestDir, spec.Move, overwrite: true, ct);
            }
        }

        var reserved = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (t, c) in keep)
        {
            if (!reserved.TryGetValue(t.DestDir, out var taken))
                reserved[t.DestDir] = taken = (await ListOrEmptyAsync(userId, server, t.DestDir, ct)).Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var name = FilePaths.UniqueName(t.Name, taken, c.Incoming.IsDir);
            taken.Add(name);
            await PlaceUnderNewNameAsync(userId, server, t, name, spec.Move, ct);
        }

        if (spec.Move)
            foreach (var folder in spec.CleanupEmpty)
                await RemoveIfEmptyAsync(userId, server, folder, ct);

        return new PlaceResult(plain.Count, replace.Count, keep.Count, skipped, usedBin);
    }

    /// <summary>
    /// DSM cannot rename on arrival, so the item goes into a scratch folder next to the destination,
    /// gets its new name there and is moved out: nothing already in the destination is touched.
    /// </summary>
    private async Task PlaceUnderNewNameAsync(Guid userId, string server, Target t, string newName, bool move, CancellationToken ct)
    {
        var scratch = FilePaths.Combine(t.DestDir, $".ipop-keep-{Guid.NewGuid():N}"[..21]);
        await files.EnsureFolderAsync(userId, server, scratch, ct);
        try
        {
            await files.CopyMoveAndWaitAsync(userId, server, [t.Src], scratch, move, overwrite: false, ct);
            var inScratch = FilePaths.Combine(scratch, t.Name);
            if (!newName.Equals(t.Name, StringComparison.Ordinal))
                await files.RenameAsync(userId, server, inScratch, newName, ct);
            await files.CopyMoveAndWaitAsync(userId, server, [FilePaths.Combine(scratch, newName)], t.DestDir, true, overwrite: false, ct);
        }
        finally
        {
            try { await files.DeleteAsync(userId, server, scratch, ct); }
            catch (SynoException) { /* an empty scratch folder is clutter, not an error */ }
        }
    }

    private async Task RemoveIfEmptyAsync(Guid userId, string server, string folder, CancellationToken ct)
    {
        var left = await ListOrEmptyAsync(userId, server, folder, ct);
        if (left.Count == 0) // a folder that still holds skipped files stays exactly as it is
            try { await files.DeleteAsync(userId, server, folder, ct); }
            catch (SynoException ex) when (!ex.IsAuthFailure && ex.Failure == NasFailure.None) { /* already gone */ }
    }

    private static List<Target> BuildTargets(PlaceSpec spec)
    {
        if (spec.Paths.Count == 0) throw new FilePlacementException("invalid_request", "Nothing to place.");
        var dest = spec.Restore ? null : FilePaths.Normalize(spec.DestDir ?? "");
        if (!spec.Restore && dest == "/") throw new FilePlacementException("invalid_target", "Choose a folder inside a share.");
        var list = new List<Target>();
        foreach (var raw in spec.Paths)
        {
            var src = FilePaths.Normalize(raw);
            var to = dest ?? FilePaths.RestoreDir(src)
                ?? throw new FilePlacementException("not_in_bin", "That item is not in a Recycle Bin.");
            if (!spec.Restore && FilePaths.IsSameOrUnder(to, src))
                throw new FilePlacementException("invalid_target", "A folder can't go into itself.");
            list.Add(new Target(src, FilePaths.NameOf(src), to));
        }
        return list;
    }
}
