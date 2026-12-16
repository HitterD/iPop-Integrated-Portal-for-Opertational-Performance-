// Files page: one row model for every view (folder, Starred, Recent, search, Recycle Bin), sorting, places
// (sites, shares, favourites) and stars/recents kept per user.
//
// Part of the Files partial class. _Imports.razor only reaches .razor files, so usings are restated in each part.
using IPop.Web.Components.Files;
using IPop.Web.Services;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Files
{
    /// <summary>A starred or recently opened item, stored per user in /api/files/prefs.</summary>
    private sealed record PlaceRef(string Server, string Path, string Name, bool IsDir, long At = 0);
    private sealed record FilesPrefs(List<PlaceRef>? Stars, List<PlaceRef>? Recent);

    private const string ViewKey = "ipop.files.view";
    private const int RecentMax = 40;

    private IJSObjectReference? fx;
    private Microsoft.AspNetCore.Components.ElementReference rootRef;
    private bool isMobile, isRecentView, sideOpen, recentSorted;
    private string? focusKey, anchorKey;
    private string? infoSite;
    private readonly HashSet<string> expandedSites = [];
    private readonly Dictionary<string, List<string>?> siteShares = [];
    private List<PlaceRef> stars = [];
    private List<PlaceRef> recent = [];
    private int _prefsVer;

    // ── Rows ───────────────────────────────────────────────────────────────────

    private bool IsRoot => currentPath == "/" && !isRecycleBin && !isStarredView && !isRecentView;
    private bool SearchMode => search.Trim().Length >= 2 && !isStarredView && !isRecentView && !isRecycleBin;
    private bool ShowLocation => isStarredView || isRecentView || SearchMode;
    private bool CanAct(FileRow r) => r.Server == server && !IsRoot && !needsCredential;
    private bool IsStarred(FileRow r) => stars.Any(s => s.Server == r.Server && s.Path == r.Item.Path);

    private static string ShareName(string sharePath) => sharePath.Trim('/');
    private static string ParentOf(string path)
    {
        var p = path.TrimEnd('/');
        var i = p.LastIndexOf('/');
        return i <= 0 ? "/" : p[..i];
    }
    private static string SiteLabel(string id) => Servers.FirstOrDefault(s => s.Id == id)?.Label ?? id.ToUpperInvariant();
    private static string Where(FileRow r) => $"{SiteLabel(r.Server)} · {ParentOf(r.Item.Path)}";
    /// "sja › SJA SPJ › KPI ICT" for a folder path, as in the mockup.
    private static string Pretty(string folder) => folder == "/" ? "/" : string.Join(" › ", folder.Split('/', StringSplitOptions.RemoveEmptyEntries));

    // DisplayRows runs several times per render and on every key press; a 5,000-row folder must not be re-sorted each time.
    private object? _rowsKey;
    private List<FileRow> _rows = [];

    private List<FileRow> DisplayRows()
    {
        var key = (items, shares, searchHits, search, sortBy, isStarredView, isRecentView, isRecycleBin, recentSorted, currentPath,
            server, _prefsVer, isRecycleBin ? CurrentBinShare() : null);
        if (Equals(key, _rowsKey)) return _rows;
        IEnumerable<FileRow> q;
        if (isStarredView) q = stars.Select(s => new FileRow(s.Server, new SynoItemDto(s.Name, s.Path, s.IsDir, 0, 0)));
        else if (isRecentView) q = recent.Select(s => new FileRow(s.Server, new SynoItemDto(s.Name, s.Path, s.IsDir, 0, s.At)));
        else if (IsRoot) q = (shares ?? []).Select(sh => new FileRow(server, new SynoItemDto(ShareName(sh), sh, true, 0, 0)));
        else q = BinFilter(items).Select(i => new FileRow(server, i));

        q = q.DistinctBy(r => r.Key);   // never two rows with one key: Blazor refuses to render siblings that share a @key
        var term = search.Trim();
        if (term.Length > 0) q = q.Where(r => r.Item.Name.Contains(term, StringComparison.OrdinalIgnoreCase));
        if (SearchMode) q = q.Concat(searchHits).DistinctBy(r => r.Key);
        // Recents read newest-first until the user asks for another order.
        _rows = isRecentView && !recentSorted ? q.ToList() : SortRows(q).ToList();
        _rowsKey = key;
        return _rows;
    }

    private IEnumerable<FileRow> SortRows(IEnumerable<FileRow> q)
    {
        var dirs = q.OrderBy(r => r.Item.IsDir ? 0 : 1);
        return sortBy switch
        {
            "name-desc" => dirs.ThenByDescending(r => r.Item.Name, StringComparer.OrdinalIgnoreCase),
            "modified" => dirs.ThenBy(r => r.Item.Mtime),
            "modified-desc" => dirs.ThenByDescending(r => r.Item.Mtime),
            "size" => dirs.ThenBy(r => r.Item.Size),
            "size-desc" => dirs.ThenByDescending(r => r.Item.Size),
            "kind" => dirs.ThenBy(r => FileKinds.Label(r.Item.Name, r.Item.IsDir)).ThenBy(r => r.Item.Name, StringComparer.OrdinalIgnoreCase),
            "kind-desc" => dirs.ThenByDescending(r => FileKinds.Label(r.Item.Name, r.Item.IsDir)).ThenBy(r => r.Item.Name, StringComparer.OrdinalIgnoreCase),
            "owner" => dirs.ThenBy(r => r.Item.Owner ?? "", StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Item.Name, StringComparer.OrdinalIgnoreCase),
            "owner-desc" => dirs.ThenByDescending(r => r.Item.Owner ?? "", StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Item.Name, StringComparer.OrdinalIgnoreCase),
            "created" => dirs.ThenBy(r => r.Item.Crtime),
            "created-desc" => dirs.ThenByDescending(r => r.Item.Crtime),
            _ => dirs.ThenBy(r => r.Item.Name, StringComparer.OrdinalIgnoreCase),
        };
    }

    private void SortBy(string key)
    {
        if (isRecentView) recentSorted = true;
        ToggleSort(key);
    }

    // ── Places: sites, shares, favourites ──────────────────────────────────────

    private List<string>? SharesFor(string site) => site == server ? shares : siteShares.GetValueOrDefault(site);

    private IReadOnlyList<SideSite> SideSites() => Servers.Select(s =>
    {
        var here = s.Id == server && !isStarredView && !isRecentView && !isRecycleBin;
        var list = SharesFor(s.Id);
        var active = here ? list?.FirstOrDefault(sh => currentPath == sh || currentPath.StartsWith(sh + "/")) : null;
        return new SideSite(s.Id, s.Label, s.Host, SiteView(s.Id), expandedSites.Contains(s.Id), here, here && IsRoot, list, active);
    }).ToList();

    private async Task ToggleSite(string site)
    {
        if (!expandedSites.Add(site)) { expandedSites.Remove(site); return; }
        await LoadSiteShares(site);
    }

    private async Task LoadSiteShares(string site)
    {
        if (site == server || siteShares.GetValueOrDefault(site) is not null) return;
        if (FileStateService.TryGetCachedShares(site, out var cached)) { siteShares[site] = cached; return; }
        if (SiteStatus(site).Css != "on") return;
        var list = await Auth.GetAsync<List<string>>($"/api/files/shares?server={site}");
        if (list is null) { await RecordSiteFailureAsync(site); StateHasChanged(); return; }
        siteShares[site] = list;
        FileStateService.SetCachedShares(site, list);
        StateHasChanged();
    }

    /// <summary>Go to a folder on any site; the single entry point for sidebar, crumbs and "Show in folder".</summary>
    private async Task GoTo(string site, string path)
    {
        var fromSpecial = isStarredView || isRecentView || isRecycleBin;
        isStarredView = isRecentView = isRecycleBin = false;
        CancelSearch(clearText: true);
        sideOpen = false;
        statusPop = null;
        if (site != server)
        {
            if (shares is not null) siteShares[server] = shares;
            server = site; credServer = site;
            shares = siteShares.GetValueOrDefault(site);
            items = [];
            backStack.Clear(); forwardStack.Clear();
            FileStateService.CurrentServer = site;
        }
        else if (path != currentPath || fromSpecial) PushHistory();
        expandedSites.Add(site);
        currentPath = path;
        selectedPaths.Clear();
        focusKey = anchorKey = null;
        FileStateService.CurrentPath = path;
        await Reload();
    }

    private void EnterStarredView()
    {
        isStarredView = true;
        isRecentView = isRecycleBin = false;
        CancelSearch(clearText: true);
        selectedPaths.Clear();
        focusKey = null;
        sideOpen = false;
    }

    private void EnterRecentView()
    {
        isRecentView = true;
        isStarredView = isRecycleBin = false;
        CancelSearch(clearText: true);
        selectedPaths.Clear();
        focusKey = null;
        sideOpen = false;
    }

    private async Task ToggleStar(FileRow r)
    {
        var at = stars.FindIndex(s => s.Server == r.Server && s.Path == r.Item.Path);
        if (at >= 0) stars.RemoveAt(at);
        else stars.Add(new PlaceRef(r.Server, r.Item.Path, r.Item.Name, r.Item.IsDir, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        _prefsVer++;
        StateHasChanged();
        await SavePrefs();
    }

    private void TouchRecent(SynoItemDto it)
    {
        if (it.IsDir) return;
        recent.RemoveAll(r => r.Server == server && r.Path == it.Path);
        recent.Insert(0, new PlaceRef(server, it.Path, it.Name, false, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        if (recent.Count > RecentMax) recent.RemoveRange(RecentMax, recent.Count - RecentMax);
        _prefsVer++;
        _ = SavePrefs();
    }

    private async Task LoadPrefs()
    {
        try
        {
            var p = await Auth.GetAsync<FilesPrefs>("/api/files/prefs");
            stars = p?.Stars ?? [];
            recent = p?.Recent ?? [];
            _prefsVer++;
        }
        catch { /* favourites are a convenience; the page works without them */ }
    }

    /// <summary>
    /// Stars used to be bare paths in this browser's localStorage, with no site attached. They
    /// were only ever shown for the current folder, so the site they came from is unknowable;
    /// the current site is the best guess. Runs once, then the key is removed.
    /// </summary>
    private async Task MigrateLocalStars()
    {
        const string legacyKey = "ipop.files.starred";
        var raw = await JS.InvokeAsync<string?>("localStorage.getItem", legacyKey);
        if (string.IsNullOrEmpty(raw)) return;
        await LoadPrefs();
        foreach (var path in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (stars.Any(s => s.Path == path)) continue;
            var name = path.TrimEnd('/')[(path.TrimEnd('/').LastIndexOf('/') + 1)..];
            // Folders vs files can't be told apart from a path; an extension is the hint.
            stars.Add(new PlaceRef(server, path, name, !name.Contains('.'), DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        }
        _prefsVer++;
        await SavePrefs();
        await JS.InvokeVoidAsync("localStorage.removeItem", legacyKey);
    }

    private async Task SavePrefs()
    {
        try { await Auth.SendAsync(HttpMethod.Put, "/api/files/prefs", new FilesPrefs(stars, recent)); }
        catch { Toasts.Show("Couldn't save your favourites.", ToastKind.Error); }
    }

    private async Task SetGridView(bool grid)
    {
        gridView = grid;
        await JS.InvokeVoidAsync("localStorage.setItem", ViewKey, grid ? "grid" : "list");
    }

    // ── Opening ────────────────────────────────────────────────────────────────

    /// <summary>Double-click / Enter: folders open in place, files Quick Look (or download).</summary>
    private async Task OpenRow(FileRow r)
    {
        if (r.Server != server || isStarredView || isRecentView || (SearchMode && !items.Any(i => i.Path == r.Item.Path)))
        {
            await Reveal(r, open: true);
            return;
        }
        if (r.Item.IsDir)
        {
            if (isRecycleBin) { PushHistory(); currentPath = r.Item.Path; selectedPaths.Clear(); await Reload(); return; }
            await GoTo(r.Server, r.Item.Path);
            return;
        }
        await OnItemClick(r.Item);
    }

    /// <summary>Take the user to where an item lives; optionally open it once there.</summary>
    private async Task Reveal(FileRow r, bool open)
    {
        var folder = r.Item.IsDir && open ? r.Item.Path : ParentOf(r.Item.Path);
        await GoTo(r.Server, folder);
        if (r.Item.IsDir && open) return;
        focusKey = anchorKey = r.Key;
        selectedPaths = [r.Item.Path];
        var fresh = items.FirstOrDefault(i => i.Path == r.Item.Path) ?? r.Item;
        PaneFor(new FileRow(r.Server, fresh));
        if (open) await OnItemClick(fresh);
        await RevealFocus();
    }

    private async Task QuickLook(FileRow r)
    {
        if (r.Item.IsDir || !IsPreviewable(r.Item.Name)) return;
        if (r.Server != server) { await Reveal(r, open: true); return; }
        await Preview(r.Item);
    }
}
