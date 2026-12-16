// Files page: NAS search (audit item 62, U-6) and the lines the virtualised list draws.
// Search reads "In '2026' · SPJ · All sites", groups results by site with a count, names the sites that were not
// searched (and why), and holds long result lists behind "Show more".
//
// Part of the Files partial class. _Imports.razor only reaches .razor files, so usings are restated in each part.
using System.Net.Http.Json;
using IPop.Web.Components.Files;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Files
{
    private sealed record SearchStartDto(string? TaskId);
    private sealed record SearchPageDto(List<SynoItemDto>? Items, int Total, bool Finished);

    private string searchScope = "folder"; // folder | site | all
    private List<FileRow> searchHits = [];
    private CancellationTokenSource? searchCts;
    private bool searchRunning;
    private int searchSitesLeft;
    private const int SearchHitCap = 500;
    /// Sites asked in the running (or last) search, and the ones still answering.
    private List<string> searchSites = [];
    private readonly HashSet<string> searchPending = [];
    /// Results shown per site before "Show more"; each click shows this many more.
    private const int SearchPage = 50;
    private readonly Dictionary<string, int> searchShown = [];

    private void OnSearchInput(ChangeEventArgs e)
    {
        search = e.Value?.ToString() ?? "";
        QueueSearch();
    }

    private void SetSearchScope(string scope)
    {
        if (searchScope == scope) return;
        searchScope = scope;
        QueueSearch();
    }

    private void CancelSearch(bool clearText)
    {
        searchCts?.Cancel();
        searchCts?.Dispose();
        searchCts = null;
        searchRunning = false;
        searchHits = [];
        searchPending.Clear();
        searchShown.Clear();
        if (clearText) { search = ""; searchSites = []; }
    }

    private void QueueSearch()
    {
        CancelSearch(clearText: false);
        if (!SearchMode) return;
        searchCts = new CancellationTokenSource();
        _ = RunSearch(search.Trim(), searchCts.Token);
    }

    private List<string> SearchTargets() => searchScope == "all"
        ? Servers.Select(s => s.Id).Where(id => id == server ? !needsCredential : SiteStatus(id).Css == "on").ToList()
        : needsCredential ? [] : [server];

    private async Task RunSearch(string term, CancellationToken ct)
    {
        try { await Task.Delay(450, ct); } catch (OperationCanceledException) { return; }
        var sites = SearchTargets();
        searchSites = sites;
        if (sites.Count == 0) { StateHasChanged(); return; }
        searchRunning = true;
        searchSitesLeft = sites.Count;
        foreach (var s in sites) searchPending.Add(s);
        StateHasChanged();
        await Task.WhenAll(sites.Select(s => SearchSite(s, term, ct)));
        if (ct.IsCancellationRequested) return;
        searchRunning = false;
        StateHasChanged();
        await JS.InvokeVoidAsync("ipop.icons");
    }

    private async Task SearchSite(string site, string term, CancellationToken ct)
    {
        string? taskId = null;
        try
        {
            string[]? paths = searchScope == "folder" && site == server && currentPath != "/" && !isRecycleBin ? [currentPath] : null;
            var res = await Auth.SendAsync(HttpMethod.Post, "/api/files/search", new { server = site, paths, pattern = term }, ct);
            if (!res.IsSuccessStatusCode) return;
            taskId = (await res.Content.ReadFromJsonAsync<SearchStartDto>(ct))?.TaskId;
            if (taskId is null) return;
            var offset = 0;
            var started = DateTime.UtcNow;
            while (!ct.IsCancellationRequested && DateTime.UtcNow - started < TimeSpan.FromSeconds(90))
            {
                var page = await Auth.GetAsync<SearchPageDto>($"/api/files/search?server={site}&taskId={Uri.EscapeDataString(taskId)}&offset={offset}", ct);
                if (page is null || ct.IsCancellationRequested) return;
                var got = page.Items ?? [];
                offset += got.Count;
                if (got.Count > 0)
                {
                    searchHits = [.. searchHits, .. got.Select(i => new FileRow(site, i))];
                    StateHasChanged();
                    _ = JS.InvokeVoidAsync("ipop.icons");
                }
                if (searchHits.Count >= SearchHitCap || (page.Finished && offset >= page.Total)) break;
                if (got.Count == 0) await Task.Delay(page.Finished ? 150 : 600, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch { /* one site failing leaves the others' results standing */ }
        finally
        {
            searchSitesLeft--;
            searchPending.Remove(site);
            if (!ct.IsCancellationRequested) _ = InvokeAsync(StateHasChanged);
            if (taskId is not null) _ = Auth.SendAsync(HttpMethod.Delete, $"/api/files/search?server={site}&taskId={Uri.EscapeDataString(taskId)}");
        }
    }

    /// <summary>"In '2026'" · "SPJ" · "All sites".</summary>
    private string ScopeFolderLabel => $"In ‘{GetBreadcrumbs().LastOrDefault()?.Name ?? serverLabel}’";

    /// <summary>One chip per site: its result count, or "not searched" with the reason (status icon + title).</summary>
    private IReadOnlyList<SearchTally> SearchTallies()
    {
        var rows = DisplayRows();
        var asked = searchScope == "all" ? Servers.Select(s => s.Id).ToList() : [server];
        return asked.Select(id =>
        {
            var searched = searchSites.Contains(id) || (id == server && searchScope != "all");
            return new SearchTally(id, SiteLabel(id), rows.Count(r => r.Server == id), searched, searchPending.Contains(id), SiteView(id));
        }).ToList();
    }

    private void ShowMoreResults(string site)
    {
        searchShown[site] = searchShown.GetValueOrDefault(site, SearchPage) + SearchPage * 4;
        StateHasChanged();
    }

    // ── The lines of the list ──────────────────────────────────────────────────

    private object? _entriesKey;
    private List<FileEntry> _entries = [];

    /// <summary>
    /// What the virtualised list draws, one 32 px line each. A folder is its rows. Search with more than one site groups the
    /// rows under "SPJ · 18 results" headings, each followed by "Show N more" when some are held back.
    /// </summary>
    private List<FileEntry> Entries()
    {
        var rows = DisplayRows();
        var grouped = SearchMode && !gridView && searchScope == "all";
        var shownKey = grouped ? string.Join(",", searchShown.Select(kv => kv.Key + kv.Value)) : "";
        var key = (rows, grouped, shownKey);
        if (Equals(key, _entriesKey)) return _entries;
        var list = new List<FileEntry>(rows.Count + 8);
        if (!grouped)
        {
            foreach (var r in rows) list.Add(new FileEntry(FileEntryKind.Row, list.Count, r));
        }
        else
        {
            foreach (var g in rows.GroupBy(r => r.Server).OrderBy(g => g.Key == server ? 0 : 1).ThenBy(g => g.Key))
            {
                var all = g.ToList();
                var limit = searchShown.GetValueOrDefault(g.Key, SearchPage);
                list.Add(new FileEntry(FileEntryKind.Group, list.Count, Site: g.Key, Count: all.Count));
                foreach (var r in all.Take(limit)) list.Add(new FileEntry(FileEntryKind.Row, list.Count, r));
                if (all.Count > limit) list.Add(new FileEntry(FileEntryKind.More, list.Count, Site: g.Key, Hidden: all.Count - limit));
            }
        }
        _entries = list;
        _entriesKey = key;
        return list;
    }
}
