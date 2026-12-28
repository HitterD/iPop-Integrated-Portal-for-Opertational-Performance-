using IPop.Application.Files;

namespace IPop.Infrastructure.Files;

/// <summary>
/// Move, copy, restore and upload without silent overwrite (audit item 62, B-4/B-5). A name that is already
/// taken is never overwritten unless the caller says so: "Replace" first moves the old item into the share's
/// Recycle Bin (only when a test delete proved the bin is on), "Keep both" picks "name (2).ext".
///
/// Safety rules: nothing is deleted unless the item is positively confirmed at its final place or in the bin;
/// when anything is in doubt the item is left where it is and the caller gets a clear failure that says where.
/// Works on the user's own NAS session.
/// </summary>
public sealed partial class FilePlacement(IFileAccessService files, BinProbeCache? probeCache = null)
{
    private readonly BinProbeCache binCache = probeCache ?? BinProbeCache.Shared;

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
            if (replaceChosen && c.InsideExisting)
                throw new FilePlacementException("replace_ancestor", $"“{c.ExistingName}” can't be replaced by something inside it: that would delete the item you are placing too. Choose Keep both or Skip.");
            if (replaceChosen && !c.RecycleBin && spec.ReplaceWithoutBin?.Contains(t.Src) != true)
                throw new FilePlacementException("no_recycle_bin", $"The old “{c.ExistingName}” can't be kept: this share's Recycle Bin could not be confirmed. Confirm that it may be replaced for good, or choose Keep both or Skip.", 409);
            (replaceChosen ? replace : keep).Add((t, c));
        }

        // Everything refused is refused above, before the first change on the NAS.
        if (spec.Restore)
            foreach (var dir in targets.Select(t => t.DestDir).Distinct(StringComparer.OrdinalIgnoreCase))
                await files.EnsureFolderAsync(userId, server, dir, ct); // parents may be gone since the delete

        foreach (var g in plain.GroupBy(t => t.DestDir, StringComparer.OrdinalIgnoreCase))
        {
            await files.CopyMoveAndWaitAsync(userId, server, g.Select(t => t.Src).ToList(), g.Key, spec.Move, overwrite: false, ct);
            await ConfirmArrivedAsync(userId, server, g.Key, g.ToList(), spec.Move, ct);
        }

        var usedBin = false;
        foreach (var (t, c) in replace)
        {
            var existing = FilePaths.Combine(t.DestDir, c.ExistingName);
            if (c.RecycleBin)
            {
                await files.DeleteManyAsync(userId, server, [existing], ct); // lands in #recycle
                await ConfirmInBinAsync(userId, server, existing, ct);       // proven before anything else is written
                await files.CopyMoveAndWaitAsync(userId, server, [t.Src], t.DestDir, spec.Move, overwrite: false, ct);
                usedBin = true;
            }
            else if (c.Incoming.IsDir != c.Existing.IsDir)
            {
                // A file and a folder cannot overwrite each other; the old one has to go first, and the user confirmed it can't be kept.
                await files.DeleteManyAsync(userId, server, [existing], ct);
                await files.CopyMoveAndWaitAsync(userId, server, [t.Src], t.DestDir, spec.Move, overwrite: false, ct);
            }
            else
            {
                await files.CopyMoveAndWaitAsync(userId, server, [t.Src], t.DestDir, spec.Move, overwrite: true, ct);
            }
            await ConfirmArrivedAsync(userId, server, t.DestDir, [t], spec.Move, ct);
        }

        var reserved = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (t, c) in keep)
        {
            if (!reserved.TryGetValue(t.DestDir, out var taken))
                reserved[t.DestDir] = taken = (await ListOrEmptyAsync(userId, server, t.DestDir, ct)).Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            await KeepBothAsync(userId, server, t, taken, spec.Move, c.Incoming.IsDir, ct);
        }

        if (spec.Move)
            foreach (var folder in spec.CleanupEmpty)
                await RemoveIfEmptyAsync(userId, server, folder, ct);

        return new PlaceResult(plain.Count, replace.Count, keep.Count, skipped, usedBin);
    }

    /// <summary>
    /// "Keep both". DSM cannot rename on arrival, so the item goes into a scratch folder next to the destination, gets its
    /// new name there and is moved out, which leaves everything already in the destination untouched. The scratch folder
    /// is removed only when it lists empty and the item is confirmed at its final path; on any doubt it is left, and the
    /// failure says where the item is.
    /// </summary>
    private async Task KeepBothAsync(Guid userId, string server, Target t, HashSet<string> taken, bool move, bool isDir, CancellationToken ct)
    {
        var scratch = FilePaths.Combine(t.DestDir, $".ipop-keep-{Guid.NewGuid():N}"[..21]);
        var inScratch = t.Name;      // what the item is called inside the scratch folder right now
        var stage = "before";        // before | in-scratch-or-source | in-scratch | moving
        try
        {
            await files.EnsureFolderAsync(userId, server, scratch, ct);
            stage = "in-scratch-or-source";
            await files.CopyMoveAndWaitAsync(userId, server, [t.Src], scratch, move, overwrite: false, ct);
            if (!await ContainsAsync(userId, server, scratch, t.Name, ct))
                throw new FilePlacementException("keep_both_incomplete", $"“{t.Name}” could not be copied next to the existing one. It is still in its original folder.", 502);
            stage = "in-scratch";

            for (var attempt = 0; attempt < 5; attempt++)
            {
                var newName = FilePaths.UniqueName(t.Name, taken, isDir);
                if (!newName.Equals(inScratch, StringComparison.Ordinal))
                {
                    await files.RenameAsync(userId, server, FilePaths.Combine(scratch, inScratch), newName, ct);
                    inScratch = newName;
                }
                stage = "moving";
                await files.CopyMoveAndWaitAsync(userId, server, [FilePaths.Combine(scratch, newName)], t.DestDir, true, overwrite: false, ct);
                stage = "in-scratch";

                // Confirmed only when the item left scratch AND sits at its final path.
                var left = await ListOrEmptyAsync(userId, server, scratch, ct);
                var there = await ListOrEmptyAsync(userId, server, t.DestDir, ct);
                if (left.Count == 0 && there.Any(i => i.Name.Equals(newName, StringComparison.OrdinalIgnoreCase)))
                {
                    await RemoveIfEmptyAsync(userId, server, scratch, CancellationToken.None);
                    taken.Add(newName);
                    return;
                }
                // The name was taken meanwhile and DSM skipped the move: the item is still in scratch. Try the next number.
                foreach (var i in there) taken.Add(i.Name);
            }
            throw new FilePlacementException("keep_both_incomplete", $"Could not find a free name for “{t.Name}”. It is safe in “{scratch}”.", 502);
        }
        catch (FilePlacementException) { throw; }
        catch (OperationCanceledException) { throw; } // whatever is in scratch stays there
        catch (SynoException ex) when (!ex.IsAuthFailure && ex.Failure is NasFailure.None or NasFailure.AccountChanged)
        {
            var where = stage switch
            {
                "before" => "Nothing was moved.",
                "in-scratch-or-source" => $"It is in its original folder or in “{scratch}”.",
                "moving" => $"It is in the destination folder as “{inScratch}” or still in “{scratch}”.",
                _ => $"It is safe in “{FilePaths.Combine(scratch, inScratch)}”.",
            };
            throw new FilePlacementException("keep_both_incomplete", $"“{t.Name}” could not be kept next to the existing one ({ex.Message}). {where}", 502);
        }
    }

    /// <summary>
    /// After a plain copy/move: each item must really have arrived. DSM skips a taken name without an error, so "no error"
    /// is not proof, and a name that is there may be somebody else's file. A move is confirmed when the source is gone as well;
    /// a copy of a file when the destination has the same size. The items that did not arrive are still where they were.
    /// </summary>
    private async Task ConfirmArrivedAsync(Guid userId, string server, string destDir, IReadOnlyList<Target> targets, bool move, CancellationToken ct)
    {
        var there = (await ListOrEmptyAsync(userId, server, destDir, ct)).GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var sources = new Dictionary<string, IReadOnlyList<SynoItem>>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        foreach (var t in targets)
        {
            var parent = FilePaths.ParentOf(t.Src);
            if (!sources.TryGetValue(parent, out var siblings)) sources[parent] = siblings = await ListOrEmptyAsync(userId, server, parent, ct);
            var src = siblings.FirstOrDefault(i => i.Name.Equals(t.Name, StringComparison.OrdinalIgnoreCase));
            var arrived = there.TryGetValue(t.Name, out var item)
                && (move ? src is null : src is null || src.IsDir || item.IsDir || src.Size == item.Size);
            if (!arrived) missing.Add(t.Name);
        }
        if (missing.Count > 0)
            throw new FilePlacementException("not_placed",
                $"{(missing.Count == 1 ? $"“{missing[0]}” was" : $"{missing.Count} items were")} not {(move ? "moved" : "copied")}: the NAS did not place {(missing.Count == 1 ? "it" : "them")}. {(missing.Count == 1 ? "It is" : "They are")} still where {(missing.Count == 1 ? "it" : "they")} were.", 502);
    }

    /// <summary>After a delete that should have gone to the bin: the item must be listed at its mirrored path in "#recycle".</summary>
    private async Task ConfirmInBinAsync(Guid userId, string server, string deletedPath, CancellationToken ct)
    {
        var mirror = FilePaths.BinPathOf(deletedPath);
        if (!await ContainsAsync(userId, server, FilePaths.ParentOf(mirror), FilePaths.NameOf(mirror), ct))
            throw new FilePlacementException("bin_not_confirmed",
                $"The old “{FilePaths.NameOf(deletedPath)}” was deleted but could not be found in the Recycle Bin. Your new file was not touched: check the Recycle Bin, then try again.", 502);
    }

    private async Task<bool> ContainsAsync(Guid userId, string server, string dir, string name, CancellationToken ct)
        => (await ListOrEmptyAsync(userId, server, dir, ct)).Any(i => i.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Removes a folder only when it lists empty: a folder that still holds something (skipped files) stays as it is.</summary>
    private async Task RemoveIfEmptyAsync(Guid userId, string server, string folder, CancellationToken ct)
    {
        try
        {
            var left = await ListOrEmptyAsync(userId, server, folder, ct);
            if (left.Count == 0 && await ExistsAsDirAsync(userId, server, folder, ct)) await files.DeleteAsync(userId, server, folder, ct);
        }
        catch (SynoException ex) when (!ex.IsAuthFailure && ex.Failure == NasFailure.None) { /* already gone, or an empty folder stays: not an error */ }
    }

    private async Task<bool> ExistsAsDirAsync(Guid userId, string server, string folder, CancellationToken ct)
        => (await ListOrEmptyAsync(userId, server, FilePaths.ParentOf(folder), ct)).Any(i => i.IsDir && i.Name.Equals(FilePaths.NameOf(folder), StringComparison.OrdinalIgnoreCase));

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
