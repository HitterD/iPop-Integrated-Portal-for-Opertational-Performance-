// Files page: selection, keyboard, type-to-select, lasso and the Cut/Copy/Paste clipboard (audit item 62, U-5).
// Keydown and the lasso rectangle live in js/files.js so they never fight text inputs; this part decides what they do.
// No shortcut is ever printed on screen (owner's decision): the keys just work.
//
// Part of the Files partial class. _Imports.razor only reaches .razor files, so usings are restated in each part.
using IPop.Web.Components.Files;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Files
{
    /// <summary>Items waiting to be pasted: Ctrl+X (move) or Ctrl+C (copy), from one site and folder.</summary>
    private sealed record Clip(string Server, List<string> Paths, bool Cut, string From);
    private Clip? clip;
    private string? moveCopySource;

    private bool IsSelected(FileRow r) => CanAct(r) && selectedPaths.Contains(r.Item.Path);
    private bool IsCut(FileRow r) => clip is { Cut: true } c && c.Server == r.Server && c.Paths.Contains(r.Item.Path);

    /// <summary>Rows in the order they are drawn (search groups them by site and may hold some back behind "Show more").</summary>
    private List<FileRow> VisibleRows() => Entries().Where(e => e.Row is not null).Select(e => e.Row!).ToList();

    private async Task OnRowClick(FileRow r, MouseEventArgs e)
    {
        if (staleRows) return;
        focusKey = r.Key;
        // Touch: a tap opens (there is no double-tap on a list), unless the user is picking items.
        if (isMobile)
        {
            if (selectedPaths.Count > 0 && CanAct(r)) { ToggleSelect(r.Item.Path); return; }
            await OpenRow(r);
            return;
        }
        if (!CanAct(r)) { selectedPaths.Clear(); anchorKey = r.Key; PaneFor(r); return; }
        if (e.ShiftKey && anchorKey is not null) SelectRange(anchorKey, r.Key, additive: e.CtrlKey || e.MetaKey);
        else if (e.CtrlKey || e.MetaKey) { ToggleSelect(r.Item.Path); anchorKey = r.Key; }
        else { selectedPaths = [r.Item.Path]; anchorKey = r.Key; }
        PaneFor(r);
    }

    private void SelectRange(string fromKey, string toKey, bool additive)
    {
        var rows = VisibleRows();
        var a = rows.FindIndex(x => x.Key == fromKey);
        var b = rows.FindIndex(x => x.Key == toKey);
        if (a < 0 || b < 0) return;
        if (!additive) selectedPaths.Clear();
        foreach (var x in rows.Skip(Math.Min(a, b)).Take(Math.Abs(a - b) + 1))
            if (CanAct(x)) selectedPaths.Add(x.Item.Path);
    }

    private void ClearSelection()
    {
        selectedPaths.Clear();
        focusKey = anchorKey = null;
        PaneFor(null);
    }

    private async Task RevealFocus()
    {
        StateHasChanged();
        if (fx is null || focusKey is null) return;
        var at = Entries().FirstOrDefault(e => e.Row?.Key == focusKey)?.Index ?? -1;
        if (at < 0) return;
        try { await fx.InvokeVoidAsync("revealIndex", at, gridView ? gridCols : 1); } catch (JSException) { }
    }

    [JSInvokable]
    public async Task OnKey(string key, bool mod, bool shift, int cols)
    {
        if (showPreview) { if (key == " ") await ClosePreview(); return; }
        if (staleRows && key is not ("Back" or "Forward" or "Escape")) return;
        var rows = VisibleRows();
        var idx = focusKey is null ? -1 : rows.FindIndex(r => r.Key == focusKey);
        var focus = idx >= 0 ? rows[idx] : null;
        var step = 0;
        switch (key)
        {
            case "Escape":
                if (statusPop is not null) statusPop = null;
                else if (search.Length > 0) CancelSearch(clearText: true);
                else if (clip is not null && selectedPaths.Count == 0) clip = null;
                else ClearSelection();
                break;
            case "Back": GoBack(); break;
            case "Forward": GoForward(); break;
            case "Up": GoUpOne(); break;
            case "a" when mod: selectedPaths = rows.Where(CanAct).Select(r => r.Item.Path).ToHashSet(); break;
            case "i" when mod: await TogglePane(); break;
            case "c" when mod: CopyToClip(cut: false); break;
            case "x" when mod: CopyToClip(cut: true); break;
            case "v" when mod: await PasteHere(); break;
            case "o" when mod:
            case "Enter": if (focus is not null) await OpenRow(focus); break;
            case " ": if (focus is not null) await QuickLook(focus); break;
            case "F2": if (focus is not null && CanAct(focus) && !isRecycleBin) OpenRenameModal(focus.Item); break;
            case "Delete":
                if (selectedPaths.Count > 0) await (isRecycleBin ? DeleteSelectedPermanently() : DeleteSelected());
                else if (focus is not null && CanAct(focus)) await (isRecycleBin ? DeleteSinglePermanently(focus.Item) : DeleteSingle(focus.Item));
                break;
            case "ArrowDown": step = gridView ? cols : 1; break;
            case "ArrowUp": step = gridView ? -cols : -1; break;
            case "ArrowRight": step = gridView ? 1 : 0; break;
            case "ArrowLeft": step = gridView ? -1 : 0; break;
            case "Home": step = int.MinValue; break;
            case "End": step = int.MaxValue; break;
        }
        if (step != 0 && rows.Count > 0)
        {
            var next = step switch
            {
                int.MinValue => 0,
                int.MaxValue => rows.Count - 1,
                _ => idx < 0 ? (step > 0 ? 0 : rows.Count - 1) : Math.Clamp(idx + step, 0, rows.Count - 1),
            };
            MoveFocus(rows[next], shift);
        }
        StateHasChanged();
        if (step != 0) await RevealFocus();
    }

    private void MoveFocus(FileRow r, bool extend)
    {
        focusKey = r.Key;
        if (extend && anchorKey is not null) SelectRange(anchorKey, r.Key, additive: false);
        else { anchorKey = r.Key; selectedPaths = CanAct(r) ? [r.Item.Path] : []; }
        PaneFor(r);
    }

    /// <summary>Backspace and Alt+Up: the enclosing folder (the share list at the top of a site).</summary>
    private void GoUpOne()
    {
        if (isStarredView || isRecentView || currentPath == "/") return;
        GoUp();
    }

    /// <summary>Typing a name's first letters jumps to it, like Finder and Explorer (the letters come from files.js).</summary>
    [JSInvokable]
    public async Task OnTypeSelect(string prefix)
    {
        if (staleRows || string.IsNullOrEmpty(prefix)) return;
        var rows = VisibleRows();
        var hit = rows.FirstOrDefault(r => r.Item.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        if (hit is null) return;
        MoveFocus(hit, extend: false);
        await RevealFocus();
    }

    // ── Lasso ──────────────────────────────────────────────────────────────────

    private HashSet<string> lassoBase = [];

    [JSInvokable]
    public void OnLassoStart(bool additive)
    {
        lassoBase = additive ? [.. selectedPaths] : [];
        if (!additive) selectedPaths.Clear();
        StateHasChanged();
    }

    /// <summary>The rectangle covers lines <paramref name="from"/>..<paramref name="to"/> of the list (or these grid tiles).</summary>
    [JSInvokable]
    public void OnLasso(int from, int to, int[]? tiles)
    {
        var entries = Entries();
        IEnumerable<FileEntry> hit = tiles is not null
            ? tiles.Where(i => i >= 0 && i < entries.Count).Select(i => entries[i])
            : entries.Skip(Math.Max(0, from)).Take(Math.Max(0, to - Math.Max(0, from) + 1));
        var rows = hit.Where(e => e.Row is not null && CanAct(e.Row)).Select(e => e.Row!).ToList();
        selectedPaths = [.. lassoBase, .. rows.Select(r => r.Item.Path)];
        if (rows.Count > 0) { focusKey = rows[^1].Key; anchorKey ??= rows[0].Key; }
        StateHasChanged();
    }

    [JSInvokable]
    public void OnLassoEnd()
    {
        // files.js swallows the click that ends the drag, so it neither clears nor replaces what the lasso picked.
        var sel = VisibleRows().Where(IsSelected).ToList();
        PaneFor(sel.Count == 1 ? sel[0] : sel.Count == 0 ? null : sel[^1]);
        StateHasChanged();
    }

    // ── Cut / Copy / Paste ─────────────────────────────────────────────────────

    private void CopyToClip(bool cut)
    {
        if (isRecycleBin || IsRoot || needsCredential || selectedPaths.Count == 0) return;
        // Named after the folder the items are in (Starred, Recent and search mix folders: the first item's folder).
        var first = selectedPaths.First();
        var parent = ParentOf(first);
        var from = parent == "/" ? serverLabel : parent[(parent.LastIndexOf('/') + 1)..];
        clip = new Clip(server, [.. selectedPaths], cut, from);   // the paste bar at the bottom shows it; no toast
    }

    private bool CanPasteHere => clip is not null && !IsRoot && !isRecycleBin && !isStarredView && !isRecentView && !needsCredential;

    private async Task PasteHere()
    {
        if (!CanPasteHere || clip is null) return;
        var c = clip;
        var paths = c.Paths.Where(p => !(c.Server == server && (p == currentPath || IsUnder(currentPath, p)))).ToList();
        if (c.Cut) paths.RemoveAll(p => c.Server == server && ParentOf(p) == currentPath);   // moving to where it already is: nothing to do
        if (paths.Count == 0) { if (c.Cut) clip = null; return; }
        moveCopyPaths = paths;
        moveCopySource = c.Server;
        targetServer = server;
        targetDestDir = currentPath;
        moveCopyMode = c.Cut ? "move" : "copy";
        if (c.Cut) clip = null;   // a move happens once; a copy can be pasted again
        await ExecuteMoveCopy();
    }
}
