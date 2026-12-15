// Files page — the Recycle Bin: per-share view, "Put back" to the original folder, empty one share
// (audit item 62, B-5/B-9).
//
// Part of the Files partial class. _Imports.razor only reaches .razor files, so usings are
// restated in each part.
using IPop.Web.Components.Files;
using IPop.Web.Services;

namespace IPop.Web.Pages;

public partial class Files
{
    /// <summary>One share's Recycle Bin as the list at the bin root shows it: its top-level items and the oldest one.</summary>
    private sealed record BinShare(string Share, int Count, long Oldest);

    private string? binShare;
    private bool showEmptyBin, emptyBinBusy;
    private List<string> emptyBinPaths = [];

    private static string ShareOfPath(string path) => path.Trim('/').Split('/')[0];

    private bool IsBinRoot => isRecycleBin && currentPath == "/";

    private List<BinShare> BinShares() => items
        .GroupBy(i => ShareOfPath(i.Path))
        .Select(g => new BinShare(g.Key, g.Count(), g.Where(i => i.Mtime > 0).Select(i => i.Mtime).DefaultIfEmpty(0).Min()))
        .OrderBy(b => b.Share, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The share the bin view shows: the one picked, else the first that has anything in it.</summary>
    private string? CurrentBinShare()
    {
        var all = BinShares();
        return all.Any(b => b.Share == binShare) ? binShare : all.FirstOrDefault()?.Share;
    }

    /// <summary>At the bin root only one share's items are listed (the bin is per share).</summary>
    private IEnumerable<SynoItemDto> BinFilter(IEnumerable<SynoItemDto> source)
        => IsBinRoot && CurrentBinShare() is { } share ? source.Where(i => ShareOfPath(i.Path) == share) : source;

    private void SelectBinShare(string share)
    {
        binShare = share;
        selectedPaths.Clear();
    }

    /// <summary>Where an item in the bin will go back to: "sja › KPI › 2026".</summary>
    private static string OriginalLocation(string binPath)
    {
        var parts = binPath.Trim('/').Split('/');
        if (parts.Length < 3) return parts.Length > 0 ? parts[0] : "";
        return string.Join(" › ", new[] { parts[0] }.Concat(parts.Skip(2).SkipLast(1)));
    }

    // ── Put back ───────────────────────────────────────────────────────────────

    private Task RestoreSingle(SynoItemDto it) => RestoreAsync([it.Path], it.Name);

    private Task RestoreSelected() => selectedPaths.Count == 0 ? Task.CompletedTask : RestoreAsync(selectedPaths.ToList(), null);

    /// <summary>Items go back where they were deleted from, with the same conflict dialog as move/copy.</summary>
    private async Task RestoreAsync(List<string> paths, string? singleName)
    {
        var placed = await PlaceWithConflictsAsync(ConflictVerb.PutBack, paths, null);
        if (placed is null) return;
        if (placed.Paths.Count > 0)
        {
            await LeaveItemsAsync(placed.Paths);
            if (placed.Paths.Count == 1 && singleName is not null)
                Toasts.ShowDetailed("Put back", $"“{singleName}” is back in {OriginalLocation(placed.Paths[0])}.", ToastKind.Success, "undo-2");
            else
                Toasts.ShowDetailed("Put back", placed.Text("put back"), ToastKind.Success, "undo-2");
        }
        selectedPaths.Clear();
        await Reload(bypassCache: true);
    }

    // ── Empty one share ────────────────────────────────────────────────────────

    /// <summary>Opens the confirmation for the share on screen: it names the share and the count (B-9).</summary>
    private Task EmptyRecycleBin()
    {
        if (CurrentBinShare() is not { } share) return Task.CompletedTask;
        emptyBinPaths = items.Where(i => ShareOfPath(i.Path) == share).Select(i => i.Path).ToList();
        showEmptyBin = emptyBinPaths.Count > 0;
        return Task.CompletedTask;
    }

    private BinShare? EmptyBinTarget => CurrentBinShare() is { } s ? BinShares().FirstOrDefault(b => b.Share == s) : null;

    private async Task ConfirmEmptyBin()
    {
        if (emptyBinBusy || EmptyBinTarget is not { } target) return;
        emptyBinBusy = true;
        try
        {
            // Only what the confirmation listed: items deleted since then stay.
            var res = await Auth.SendAsync(HttpMethod.Post, "/api/files/recycle/empty", new { server, share = target.Share, paths = emptyBinPaths });
            showEmptyBin = false;
            if (res.IsSuccessStatusCode)
                Toasts.ShowDetailed("Emptied", $"The Recycle Bin of “{target.Share}” is empty.", ToastKind.Success, "trash-2");
            else
                Toasts.Show(await ErrorTextAsync(res, "Could not empty the Recycle Bin."), ToastKind.Error);
            selectedPaths.Clear();
            await Reload(bypassCache: true);
        }
        finally { emptyBinBusy = false; }
    }
}
