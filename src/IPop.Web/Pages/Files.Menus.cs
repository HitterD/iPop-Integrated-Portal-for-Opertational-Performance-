// Files page: right-click menus, the column picker, the folded breadcrumb menu and drag-and-drop moves.
//
// Part of the Files partial class. _Imports.razor only reaches .razor files, so usings are restated in each part.
using IPop.Web.Components;
using IPop.Web.Components.Files;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Files
{
    private bool ctxOpen;
    private (double X, double Y)? ctxAt;
    private ContextMenu? ctxMenu;
    private IReadOnlyList<ContextMenu.Item> ctxItems = [];

    private static Func<Task> Do(Action a) => () => { a(); return Task.CompletedTask; };

    private void OpenItemMenu(FileRow r, MouseEventArgs e)
    {
        if (staleRows) return;
        focusKey = r.Key;
        // Right-clicking outside the selection retargets it, like Finder.
        if (CanAct(r) && !selectedPaths.Contains(r.Item.Path)) { selectedPaths = [r.Item.Path]; anchorKey = r.Key; PaneFor(r); }
        ctxItems = selectedPaths.Count > 1 && CanAct(r) ? SelectionMenu() : ItemMenu(r);
        _ = ShowMenu(e);
    }

    private void OpenBlankMenu(MouseEventArgs e)
    {
        if (needsCredential) return;
        ClearSelection();
        ctxItems = BlankMenu();
        _ = ShowMenu(e);
    }

    private Task OpenSortMenu(MouseEventArgs e)
    {
        ctxItems = SortMenu();
        return ShowMenu(e, anchored: true);
    }

    /// <summary>Opens at the pointer; a menu that belongs to a button (or one opened from the keyboard) opens under the button.</summary>
    private async Task ShowMenu(MouseEventArgs e, bool anchored = false)
    {
        var at = (e.ClientX, e.ClientY);
        if ((anchored || at is (0, 0)) && fx is not null)
            try { var r = await fx.InvokeAsync<double[]>("activeRect"); at = (r[0], r[3] + 4); } catch (JSException) { }
        ctxOpen = true;
        ctxAt = at;
        StateHasChanged();
    }

    private List<ContextMenu.Item> ItemMenu(FileRow r)
    {
        var it = r.Item;
        var act = CanAct(r);
        var list = new List<ContextMenu.Item>
        {
            new(it.IsDir ? "Open" : IsPreviewable(it.Name) ? "Quick Look" : "Open", it.IsDir ? "folder-open" : "eye", () => OpenRow(r)),
        };
        if (!it.IsDir && !isRecycleBin && IsFullViewable(it.Name) && r.Server == server)
            list.Add(new("Open full view", "maximize-2", () => OpenFullView(it)));
        if (!it.IsDir && !isRecycleBin && IsCoAuthorable(it.Name) && r.Server == server)
            list.Add(new("Open to edit", "users", async () => { TouchRecent(it); await JS.InvokeVoidAsync("open", GetEditorUrl(it), "_blank"); }));
        if (r.Server == server && !isRecycleBin && !IsRoot)
            list.Add(new("Open in File Explorer", "external-link", () => OpenInExplorerFor(it)));
        if (ShowLocation) list.Add(new("Show in enclosing folder", "folder", () => Reveal(r, open: false)));

        if (isRecycleBin && act)
        {
            list.Add(ContextMenu.Item.Divider());
            list.Add(new("Put back", "undo-2", () => RestoreSingle(it)));
            list.Add(new("Delete immediately", "trash-2", () => DeleteSinglePermanently(it), Danger: true));
            return list;
        }

        list.Add(ContextMenu.Item.Divider());
        if (!it.IsDir && r.Server == server) list.Add(new("Download", "download", () => Download(it)));
        list.Add(new(IsStarred(r) ? "Remove from Starred" : "Add to Starred", "star", () => ToggleStar(r)));
        list.Add(new("Get Info", "info", async () => { if (!showPane) await TogglePane(); PaneFor(r); }));
        list.Add(new("Copy path", "copy", () => CopyText(it.Path, "Path copied")));
        if (act)
        {
            list.Add(new("Share link…", "link", () => OpenShareModal(it)));
            if (!it.IsDir) list.Add(new("Send by mail", "mail", Do(() => ShareViaMail(it))));
            list.Add(ContextMenu.Item.Divider());
            list.Add(new("Cut", "scissors", Do(() => CopyToClip(cut: true))));
            list.Add(new("Copy", "clipboard-copy", Do(() => CopyToClip(cut: false))));
            list.Add(new("Rename…", "pencil", Do(() => OpenRenameModal(it))));
            list.Add(new("Move or copy…", "folder-input", Do(() => OpenMoveCopyModal(it))));
            list.Add(ContextMenu.Item.Divider());
            list.Add(new("Move to Recycle Bin", "trash-2", () => DeleteSingle(it), Danger: true));
        }
        return list;
    }

    private List<ContextMenu.Item> SelectionMenu()
    {
        var n = selectedPaths.Count;
        if (isRecycleBin)
            return
            [
                ContextMenu.Item.Header($"{n} items"),
                new("Put back", "undo-2", RestoreSelected),
                new("Delete immediately", "trash-2", DeleteSelectedPermanently, Danger: true),
            ];
        return
        [
            ContextMenu.Item.Header($"{n} items"),
            new("Download as ZIP", "download", DownloadSelectedZip),
            new("Cut", "scissors", Do(() => CopyToClip(cut: true))),
            new("Copy", "clipboard-copy", Do(() => CopyToClip(cut: false))),
            new("Move or copy…", "folder-input", Do(OpenMoveCopySelected)),
            ContextMenu.Item.Divider(),
            new("Move to Recycle Bin", "trash-2", DeleteSelected, Danger: true),
        ];
    }

    private List<ContextMenu.Item> BlankMenu()
    {
        var list = new List<ContextMenu.Item>();
        var inFolder = !IsRoot && !isRecycleBin && !isStarredView && !isRecentView;
        if (inFolder)
        {
            list.Add(new("New folder", "folder-plus", Do(OpenNewFolderModal)));
            list.Add(new("Upload files…", "upload", PickFiles));
            if (CanPasteHere) list.Add(new("Paste here", "clipboard-paste", PasteHere));
            list.Add(ContextMenu.Item.Divider());
        }
        if (IsBinRoot && CurrentBinShare() is not null) { list.Add(new($"Empty “{CurrentBinShare()}”…", "trash-2", EmptyRecycleBin, Danger: true)); list.Add(ContextMenu.Item.Divider()); }
        list.Add(new("as List", "list", () => SetGridView(false), Checked: !gridView));
        list.Add(new("as Icons", "layout-grid", () => SetGridView(true), Checked: gridView));
        list.Add(ContextMenu.Item.Divider());
        list.AddRange(SortMenu());
        if (inFolder)
        {
            list.Add(ContextMenu.Item.Divider());
            list.Add(new("Copy folder path", "copy", () => CopyText(currentPath, "Path copied")));
            list.Add(new("Refresh", "refresh-cw", ForceRefresh));
        }
        return list;
    }

    private List<ContextMenu.Item> SortMenu() =>
    [
        ContextMenu.Item.Header("Sort by"),
        new("Name", "a-large-small", Do(() => SortBy("name")), Checked: sortBy.StartsWith("name")),
        new("Kind", "shapes", Do(() => SortBy("kind")), Checked: sortBy.StartsWith("kind")),
        new("Date modified", "clock", Do(() => { SortBy("modified-desc"); if (sortBy == "modified-desc-desc") sortBy = "modified"; }), Checked: sortBy.StartsWith("modified")),
        new("Size", "hard-drive", Do(() => { sortBy = sortBy == "size-desc" ? "size" : "size-desc"; }), Checked: sortBy.StartsWith("size")),
    ];

    /// <summary>U-3: the optional columns. Name, Date Modified and Size always show.</summary>
    private Task OpenColumnMenu(MouseEventArgs e)
    {
        ctxItems =
        [
            ContextMenu.Item.Header("Show columns"),
            new("Owner", "user-round", () => SetColumn("owner", !colOwner), Checked: colOwner),
            new("Date Created", "calendar-plus", () => SetColumn("created", !colCreated), Checked: colCreated),
            ContextMenu.Item.Divider(),
            new("Reset column widths", "rotate-ccw", ResetColumnWidths),
        ];
        return ShowMenu(e, anchored: true);
    }

    /// <summary>U-2: the folders folded into "…" in a long breadcrumb.</summary>
    private Task OpenCrumbMenu((IReadOnlyList<(string Name, string Path)> Hidden, MouseEventArgs Args) m)
    {
        ctxItems = m.Hidden.Select(h => new ContextMenu.Item(h.Name, "folder", () => Navigate(h.Path))).ToList();
        return ShowMenu(m.Args, anchored: true);
    }

    private async Task CopyText(string text, string toast)
    {
        try
        {
            await JS.InvokeVoidAsync("navigator.clipboard.writeText", text);
            Toasts.Show(toast, ToastKind.Success);
        }
        catch (JSException) { Toasts.Show("Clipboard is blocked by the browser.", ToastKind.Error); }
    }

    // ── Drag & drop (NAS-side move/copy) ───────────────────────────────────────

    [JSInvokable]
    public void OnDragStart(string key)
    {
        var path = key[(key.IndexOf(':') + 1)..];
        if (!selectedPaths.Contains(path)) { selectedPaths = [path]; focusKey = anchorKey = key; StateHasChanged(); }
    }

    [JSInvokable]
    public async Task OnDropItems(string key, string destServer, string destPath, bool copy)
    {
        var srcPath = key[(key.IndexOf(':') + 1)..];
        var paths = selectedPaths.Contains(srcPath) ? selectedPaths.ToList() : [srcPath];
        var site = string.IsNullOrEmpty(destServer) ? server : destServer;
        // Dropping a folder into itself (or where it already is) does nothing, like Finder.
        paths.RemoveAll(p => site == server && (p == destPath || IsUnder(destPath, p) || ParentOf(p) == destPath));
        if (paths.Count == 0) return;
        moveCopyPaths = paths;
        targetServer = site;
        targetDestDir = destPath;
        moveCopyMode = copy ? "copy" : "move";
        await ExecuteMoveCopy();
    }
}
