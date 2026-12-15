namespace IPop.Web.Services;

// Name clashes in Files: the data the dialog shows and the flow that asks about each one (audit item 62, B-4/B-5).

public enum ConflictVerb { Upload, Move, Copy, PutBack }
public enum ConflictChoice { Skip, Replace, KeepBoth, Stop }

public record ConflictSideDto(bool IsDir, long Size, long Mtime, int? Items);
/// <summary>
/// Shape of /api/files/conflicts: an incoming item whose name is already taken in <c>DestDir</c>. <c>RecycleBin</c> is true only when
/// the server proved that deleting there lands in the share's Recycle Bin, so "Replace" can be undone.
/// </summary>
public record ConflictDto(string Path, string Name, string DestDir, string ExistingName, string KeepBothName,
    ConflictSideDto Incoming, ConflictSideDto Existing, bool RecycleBin, bool Self, bool InsideExisting = false)
{
    /// <summary>"Replace" is not offered: it would delete the incoming item itself (a copy into its own folder, or into a folder that contains it).</summary>
    public bool CannotReplace => Self || InsideExisting;
}
public record ConflictsResponse(List<ConflictDto>? Conflicts);

public sealed record ConflictPrompt(ConflictVerb Verb, ConflictDto Conflict, int ItemCount, int Index, int OfTotal, string DestLabel);
/// <summary><c>ConfirmedNoBin</c>: for Replace on a share whose Recycle Bin could not be confirmed, the user agreed that the old copy is gone for good.</summary>
public sealed record ConflictDecision(ConflictChoice Choice, bool ApplyToRest, bool ConfirmedNoBin = false);

/// <summary>Items that go to one folder in one request. <c>DestDir</c> is null for a put-back (each item has its own folder).</summary>
public sealed record PlacementBatch(string? DestDir, List<string> Paths, List<string> Replace, List<string> KeepBoth, List<string> ReplaceWithoutBin);

/// <summary>What to send to the API once every clash is decided. <c>Stopped</c>: the user cancelled, nothing may happen.</summary>
public sealed class PlacementPlan
{
    public List<PlacementBatch> Batches { get; } = [];
    /// <summary>Source folders that were merged into an existing folder; removed after a move, only when empty.</summary>
    public List<string> CleanupEmpty { get; } = [];
    public int Skipped { get; set; }
    public bool Stopped { get; set; }
    public int ItemCount => Batches.Sum(b => b.Paths.Count);
}

/// <summary>
/// Decides, for a move/copy/put-back, what happens to every item whose name is taken. Asks per conflict (with "do the same
/// for the rest"); a folder that meets a folder is merged: "Replace" opens it and asks about each file inside.
/// The I/O is injected so the rules are testable without a browser.
/// </summary>
public sealed class FileConflictFlow(
    Func<IReadOnlyList<string>, string?, bool, Task<List<ConflictDto>?>> check,
    Func<string, Task<List<SynoItemDto>?>> listFolder,
    Func<ConflictPrompt, Task<ConflictDecision>> ask)
{
    private ConflictChoice? _all;
    private bool _noBinOk; // the user confirmed "replace for good" together with "do the same for the rest"
    private int _asked, _total;

    /// <param name="paths">Source paths. <paramref name="destDir"/> is null for a put-back (each item goes to its own old folder).</param>
    public async Task<PlacementPlan> PlanAsync(ConflictVerb verb, IReadOnlyList<string> paths, string? destDir, string destLabel)
    {
        var plan = new PlacementPlan();
        if (!await ResolveAsync(verb, paths, destDir, destLabel, paths.Count, plan)) plan.Stopped = true;
        return plan;
    }

    private async Task<bool> ResolveAsync(ConflictVerb verb, IReadOnlyList<string> paths, string? destDir, string destLabel, int itemCount, PlacementPlan plan)
    {
        var conflicts = await check(paths, destDir, verb != ConflictVerb.Copy)
            ?? throw new InvalidOperationException("The conflict check did not answer.");
        _total += conflicts.Count;
        var byPath = conflicts.ToDictionary(c => c.Path, StringComparer.Ordinal);
        var batch = new PlacementBatch(destDir, [], [], [], []);
        plan.Batches.Add(batch);
        foreach (var path in paths)
        {
            if (!byPath.TryGetValue(path, out var c)) { batch.Paths.Add(path); continue; }
            var choice = _all;
            var merge = c.Incoming.IsDir && c.Existing.IsDir;
            // A remembered Replace never reaches a share whose Recycle Bin is unconfirmed without a fresh yes.
            if (choice == ConflictChoice.Replace && !c.RecycleBin && !merge && !c.CannotReplace && !_noBinOk) choice = null;
            var confirmedNoBin = _noBinOk;
            if (choice is null)
            {
                _asked++;
                var d = await ask(new ConflictPrompt(verb, c, itemCount, _asked, Math.Max(_total, _asked), destLabel));
                if (d.Choice == ConflictChoice.Stop) return false;
                choice = d.Choice;
                confirmedNoBin = d.ConfirmedNoBin;
                if (d.ApplyToRest) { _all = choice; _noBinOk = d.ConfirmedNoBin; }
            }
            if (choice == ConflictChoice.Replace && c.CannotReplace) choice = ConflictChoice.KeepBoth; // never replace an item with itself or its own folder
            switch (choice)
            {
                case ConflictChoice.Skip: plan.Skipped++; break;
                case ConflictChoice.KeepBoth: batch.Paths.Add(path); batch.KeepBoth.Add(path); break;
                case ConflictChoice.Replace when c.Incoming.IsDir && c.Existing.IsDir:
                    // Folder meets folder: Replace is a merge. Ask about each file inside, then tidy the source folder.
                    var inside = await listFolder(path) ?? throw new InvalidOperationException("Could not open the folder to merge it.");
                    var target = c.DestDir.TrimEnd('/') + "/" + c.ExistingName;
                    if (inside.Count > 0 && !await ResolveAsync(verb, inside.Select(i => i.Path).ToList(), target, c.ExistingName, inside.Count, plan))
                        return false;
                    plan.CleanupEmpty.Add(path);
                    break;
                default:
                    batch.Paths.Add(path); batch.Replace.Add(path);
                    if (!c.RecycleBin && confirmedNoBin) batch.ReplaceWithoutBin.Add(path);
                    break;
            }
        }
        return true;
    }

    /// <summary>
    /// Upload version: the files exist only in the browser, so the API compares names. Returns one mode per file
    /// ("send", "skip", "replace", "keep"), or null when the user stopped before anything was sent.
    /// </summary>
    public static async Task<string[]?> PlanUploadAsync(IReadOnlyList<string> names, IReadOnlyList<long> sizes, IReadOnlyList<long> modified, string destLabel,
        Func<IReadOnlyList<string>, Task<List<ConflictDto>?>> checkNames, Func<ConflictPrompt, Task<ConflictDecision>> ask)
    {
        var found = await checkNames(names) ?? throw new InvalidOperationException("The conflict check did not answer.");
        var modes = Enumerable.Repeat("send", names.Count).ToArray();
        ConflictChoice? all = null;
        var noBinOk = false;
        var asked = 0;
        for (var i = 0; i < names.Count; i++)
        {
            var c = found.FirstOrDefault(x => x.Name.Equals(System.IO.Path.GetFileName(names[i]), StringComparison.OrdinalIgnoreCase));
            if (c is null) continue;
            var choice = all;
            if (choice == ConflictChoice.Replace && !c.RecycleBin && !noBinOk) choice = null;
            var confirmedNoBin = noBinOk;
            if (choice is null)
            {
                var withMine = c with { Incoming = new ConflictSideDto(false, sizes[i], modified[i] / 1000, null) }; // JS gives milliseconds
                var d = await ask(new ConflictPrompt(ConflictVerb.Upload, withMine, names.Count, ++asked, found.Count, destLabel));
                if (d.Choice == ConflictChoice.Stop) return null;
                choice = d.Choice;
                confirmedNoBin = d.ConfirmedNoBin;
                if (d.ApplyToRest) { all = choice; noBinOk = d.ConfirmedNoBin; }
            }
            modes[i] = choice switch { ConflictChoice.Skip => "skip", ConflictChoice.Replace => c.RecycleBin ? "replace" : confirmedNoBin ? "replace-nobin" : "keep", _ => "keep" };
        }
        return modes;
    }
}

/// <summary>The conflict check itself failed (network, NAS): the operation does not start, so nothing is changed.</summary>
public sealed class FilesCheckException(string message) : Exception(message);
