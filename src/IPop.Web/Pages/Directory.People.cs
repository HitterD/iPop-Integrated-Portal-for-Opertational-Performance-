using IPop.Web.Layout;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

/// Directory: page state, loading, filters, export, presence and the phone back button.
public partial class Directory
{
    [CascadingParameter] public MainLayout Layout { get; set; } = default!;
    private const int PageSize = 120;
    private bool loading = true;
    private string? loadError;
    private int page = 1, total;
    private Employee? selected;
    private List<Employee> people = [];
    private bool isGridView;
    private bool favOnly;
    private string selectedSort = "name-asc";
    private bool sortOpen;
    private static readonly string[] SortOptions = ["name-asc", "name-desc", "status-asc"];
    private static string SortLabel(string key) => key switch
    {
        "name-desc" => "Name Z–A",
        "status-asc" => "Online first",
        _ => "Name A–Z",
    };
    private async Task PickSort(string key)
    {
        sortOpen = false;
        if (selectedSort == key) return;
        selectedSort = key;
        await OnSortChanged();
    }
    private int allPeopleCount => (dirStructure?.Sites.Sum(s => s.MemberCount) ?? 0) + (dirStructure?.NoDivisionCount ?? 0);

    private async Task OnSortChanged() => await Reload(1, replace: true);

    /// key = Employee.Key (the user id; a NIK only for a row without one). Mail resolves either.
    private void OpenMailWith(string key) { if (Guid.TryParse(key, out var id)) Nav.NavigateTo(PLinks.Mail(id)); }

    private DirectoryConnectionState ConnectionState => Auth.ConnectionState;
    private int TotalPages => total == 0 ? 1 : (int)Math.Ceiling(total / (double)PageSize);

    // Master-detail tree state
    private DirectoryStructureNodeDto? dirStructure;
    private bool structureLoading = true;
    // Tree selection: a Plant (site), a Division/sub-division (department subtree) or a
    // Department (division) — each filters the list through its own employees query param.
    private sealed record TreeSelection(string Kind, string Code, string Name, string SiteCode);
    private TreeSelection? selection;
    private bool treeOpen;
    private string? notice;
    private bool noticeIsError;

    // People search is independent from the local organization-name search.
    private string? searchQ;

    /// Header tab counts come from the server, not the loaded page: the list is paged, so
    /// counting `people` reported 0 online whenever nobody on the current page was online.
    /// Falls back to the loaded page until the structure call lands.
    private DirectoryPresenceCountsDto PresenceCounts => dirStructure?.PresenceCounts ?? new DirectoryPresenceCountsDto(
        total,
        people.Count(p => p.Status == "on"),
        people.Count(p => p.Status == "busy"),
        people.Count(p => p.Status == "away"),
        people.Count(p => p.Status == "off"));

    protected override void OnInitialized()
    {
        // ipop-25: make the shell search's placeholder explicit here too, so the
        // default in SetHeader stays a fallback rather than Directory-specific copy.
        Layout.SetHeader("Directory", "People");
        Phone.Changed += PhoneChanged;
        Layout.SearchChanged += OnSearchChanged;
        Auth.PresenceChangedById += OnPresenceChanged;
        Auth.DirectoryChanged += OnDirectoryChanged;
        Auth.MeChanged += OnAccountChanged;
        Auth.ConnectionStateChanged += OnConnectionStateChanged;
        Favorites.Changed += OnFavoritesChanged;
    }

    // ---- CSV export (current search/filter results) ----
    private bool exporting;

    private async Task ExportCsv()
    {
        if (exporting) return;
        exporting = true;
        try
        {
            // Server-side export: the same filters (division + query + presence) apply to the WHOLE result
            // set, not the one page on screen. Fetched with the Bearer (window.open carries no auth header).
            var url = $"/api/directory/employees/export.csv?{QueryParameters}";
            var res = await Auth.SendAsync(HttpMethod.Get, url);
            if (!res.IsSuccessStatusCode)
            {
                notice = $"Export failed ({(int)res.StatusCode}).";
                noticeIsError = true;
                return;
            }
            var bytes = await res.Content.ReadAsByteArrayAsync();
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmm");
            await JS.InvokeVoidAsync("ipop.download", Convert.ToBase64String(bytes), $"directory-{stamp}.csv");
            // Counted from the file: searching inside a unit, the export holds that unit only, not everyone listed.
            notice = $"Downloaded CSV for the current scope ({CsvRows(bytes):N0} matching people).";
            noticeIsError = false;
        }
        catch (Exception ex)
        {
            notice = $"Export failed: {ex.Message}";
            noticeIsError = true;
        }
        finally
        {
            exporting = false;
            StateHasChanged();
        }
    }

    /// Records after the header line; a line break inside a quoted field does not end a record.
    internal static int CsvRows(byte[] csv)
    {
        var lines = 0;
        var quoted = false;
        foreach (var b in csv)
        {
            if (b == '"') quoted = !quoted;
            else if (b == '\n' && !quoted) lines++;
        }
        return Math.Max(0, lines - 1);
    }

    protected override async Task OnInitializedAsync()
    {
        // Phone: the people list comes from its own (cached) feed, so start it right away instead of
        // after the structure + desktop page round-trips. Revisits paint the cached list at once.
        if (Phone.IsPhone && !phoneLoaded && !phoneLoading) _ = InvokeAsync(LoadPhonePeople);
        // Structure (tree, counts) is cached the same way, so the subtitle and tabs paint at once too.
        if (Cache.Peek<DirectoryStructureNodeDto>(StructureCacheKey) is { } cachedStructure)
        {
            dirStructure = cachedStructure; navigation.Load(cachedStructure); SyncSelection();
        }
        await LoadStructure();
        await RestoreNavigation();
        _ = LoadFavoritesAsync();
        await Reload(1, replace: true);
        await SelectFromQuery();
        Nav.LocationChanged += OnLocationChanged;
    }

    // Old ⌘K links (/directory?nik=…, a NIK or a user id) — filter to that person by name and select them.
    private async Task SelectFromQuery()
    {
        var key = System.Web.HttpUtility.ParseQueryString(Nav.ToAbsoluteUri(Nav.Uri).Query)["nik"];
        if (string.IsNullOrWhiteSpace(key)) return;
        // Legacy link: search by the person's name, never put the key in the search box.
        DirectoryEmployeeDto? d = null;
        try { d = await Auth.GetAsync<DirectoryEmployeeDto>($"/api/chat/users/{Uri.EscapeDataString(key)}"); } catch { }
        if (d is null) return;
        searchQ = d.Name;
        await Reload(1, replace: true);
        selected = people.FirstOrDefault(p => d.UserId is { } id ? p.UserId == id : !string.IsNullOrEmpty(d.Nik) && string.Equals(p.Nik, d.Nik, StringComparison.OrdinalIgnoreCase)) ?? selected;
        StateHasChanged();
    }

    private void OnLocationChanged(object? sender, Microsoft.AspNetCore.Components.Routing.LocationChangedEventArgs e)
        => _ = InvokeAsync(SelectFromQuery);

    private const string StructureCacheKey = "directory-structure";
    private async Task LoadStructure()
    {
        structureLoading = dirStructure is null;
        var fresh = await Auth.GetAsync<DirectoryStructureNodeDto>("/api/directory/structure");
        structureLoading = false;
        if (fresh is not null) { dirStructure = fresh; Cache.Put(StructureCacheKey, fresh); }
        if (dirStructure is not null) { navigation.Load(dirStructure); SyncSelection(); }
        if (dirStructure is not null) Layout.SetSubtitle($"{allPeopleCount:N0} people · {PresenceCounts.Online:N0} online");
        StateHasChanged();
    }

    private string SelectionParam => selection switch
    {
        { Kind: "site" } s => $"siteCode={Uri.EscapeDataString(s.SiteCode)}",
        { Kind: "dept" } s => $"siteCode={Uri.EscapeDataString(s.SiteCode)}&departmentCode={Uri.EscapeDataString(s.Code)}",
        { } s => $"siteCode={Uri.EscapeDataString(s.SiteCode)}&divisionCode={Uri.EscapeDataString(s.Code)}",
        null => "divisionCode=",
    };
    private async Task ClearDivisionFilter()
    {
        navigation.SelectedKey = null; selection = null;
        await CloseTree(); await SaveNavigation(); await Reload(1, replace: true);
    }

    private CancellationTokenSource? searchWait;
    private static readonly TimeSpan SearchPause = TimeSpan.FromMilliseconds(150);

    // ipop-35: void handler + InvokeAsync so an exception inside the await surfaces via
    // the module notice instead of vanishing as an async-void unhandled error.
    private void OnSearchChanged() => _ = InvokeAsync(async () =>
    {
        try
        {
            searchWait?.Cancel();
            var wait = searchWait = new CancellationTokenSource();
            var typed = string.IsNullOrWhiteSpace(Layout.SearchQuery) ? null : Layout.SearchQuery.Trim();
            // The old results stay on screen with a running line until the new ones are in.
            searching = true;
            StateHasChanged();
            if (typed is not null) { try { await Task.Delay(SearchPause, wait.Token); } catch (OperationCanceledException) { return; } }
            searchQ = typed;
            await Reload(1, replace: true, quiet: true);
        }
        catch (Exception ex)
        {
            searching = false;
            noticeIsError = true;
            notice = $"Search failed: {ex.Message}";
            StateHasChanged();
        }
    });

    private void DismissNotice() => notice = null;

    // Presence filter, passed to the employees endpoint (presence=on|busy|away|off).
    private string presenceFilter = "";

    private static string PresenceFilterLabel(string status) => status switch
    {
        "on" => "Online",
        "busy" => "Busy",
        "away" => "Away",
        "off" => "Offline",
        _ => "All"
    };

    private async Task SetPresenceFilter(string status)
    {
        if (presenceFilter == status) return;
        presenceFilter = status;
        await Reload(1, replace: true);
    }

    /// key = Employee.Key: Chat's ?p= and /api/calls take a user id (a NIK still works for old rows).
    private void OpenChatWith(string key) { if (Guid.TryParse(key, out var id)) Nav.NavigateTo(PLinks.Chat(id)); }

    private async Task StartCallWith(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var room = await CallSvc.CreateAsync(key);
        if (room is not null) Nav.NavigateTo("/calls");
    }

    /// Phone person page "Video" (only while 1:1 video is switched on): the same call, camera on once connected.
    private async Task StartVideoCallWith(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var room = await CallSvc.CreateVideoAsync(key);
        if (room is not null) Nav.NavigateTo("/calls");
    }

    /// The failed load was a next page (Retry asks for it again); otherwise Retry reads the list from the start.
    private bool appendFailed;

    /// quiet: keep the rows on screen while the new ones load (typing a search, a presence change).
    /// keepPlace: the same list read again, so the reader is not moved.
    private async Task Reload(int requestedPage, bool replace, bool quiet = false, int pageSize = PageSize, bool keepPlace = false)
    {
        var generation = ++requestGeneration;
        var account = Auth.Me?.Nik;
        var query = QueryParameters;
        var asked = searchQ;
        if (replace && !quiet) loading = true;
        var result = await Auth.GetAsync<DirectoryPageDto>($"/api/directory/employees?page={requestedPage}&pageSize={pageSize}&{query}");
        if (disposed || generation != requestGeneration || account != Auth.Me?.Nik || query != QueryParameters) return;
        loading = false; searching = false;
        if (result is null) { loadError = "Could not load the directory."; appendFailed = !replace; if (replace && !quiet) people = []; StateHasChanged(); return; }
        total = result.Total;
        // A refresh asks for everything already loaded in one go; paging goes on from there.
        page = (int)Math.Ceiling(Math.Max(1, (requestedPage - 1) * pageSize + result.Items.Length) / (double)PageSize);
        var mapped = result.Items.Select(Map).ToList();
        if (replace) people = mapped; else people = people.Concat(mapped).DistinctBy(p => p.Key).ToList();
        shownQ = asked; shownFuzzy = result.Fuzzy; shownInScope = result.InScope;
        selected = selected is null ? null : people.FirstOrDefault(p => p.Key == selected.Key) ?? selected;
        loadError = null;
        StateHasChanged();
        if (replace && !keepPlace) await ScrollListToTop();
    }

    /// Read the loaded rows again without moving the reader.
    private Task Refresh() => Reload(1, replace: true, quiet: true, pageSize: RefreshSize(people.Count), keepPlace: true);

    /// Whole pages, so paging can go on from there: the server answers 5,000 rows at most, 4,920 of them in full pages.
    internal static int RefreshSize(int loaded) => Math.Clamp((loaded + PageSize - 1) / PageSize * PageSize, PageSize, 5000 / PageSize * PageSize);

    private Task Retry()
    {
        loadError = null;
        return appendFailed ? LoadNext() : Reload(1, replace: true);
    }

    private void OnDirectoryChanged() => _ = InvokeAsync(async () =>
    {
        await LoadStructure();
        await Refresh();
        if (phoneLoaded) await LoadPhonePeople();
    });

    /// presenceChangedById (item 230 step B): rows are matched on the user id, never the NIK.
    private void OnPresenceChanged(Guid userId, string status) => _ = InvokeAsync(() =>
    {
        var phoneIndex = phonePeople.FindIndex(p => p.UserId == userId);
        if (phoneIndex >= 0) { phonePeople[phoneIndex] = phonePeople[phoneIndex] with { Status = status }; if (selected?.UserId == userId) selected = phonePeople[phoneIndex]; StateHasChanged(); }
        var favorite = favoritePeople.FindIndex(p => p.UserId == userId);
        if (favorite >= 0) { favoritePeople[favorite] = favoritePeople[favorite] with { Status = status }; StateHasChanged(); }
        var index = people.FindIndex(p => p.UserId == userId);
        if (index >= 0)
        {
            var updated = people[index] with { Status = status, LastSeenAt = status == "off" ? DateTime.UtcNow : people[index].LastSeenAt };
            people[index] = updated;
            if (selected?.UserId == userId) selected = updated;
            StateHasChanged();
        }
        SchedulePresenceRefresh();
    });

    // The tab counts and "N online" subtitle come from /api/directory/structure, and a
    // presence-filtered list gains/loses people as statuses change — re-read both, debounced
    // so a burst of logins is one round-trip. Quiet: no skeleton, loaded list kept otherwise.
    private CancellationTokenSource? _presenceRefresh;

    private void SchedulePresenceRefresh()
    {
        _presenceRefresh?.Cancel();
        var cts = _presenceRefresh = new CancellationTokenSource();
        _ = InvokeAsync(async () =>
        {
            // Every open Directory hears every sign-in at once; spread the re-reads out.
            try { await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(2000, 6000)), cts.Token); } catch (OperationCanceledException) { return; }
            // Presence moves only the tab counters: fetch those, not the whole org tree.
            var counts = await Auth.GetAsync<DirectoryPresenceCountsDto>("/api/directory/presence-counts");
            if (cts.IsCancellationRequested) return;
            if (counts is not null && dirStructure is not null)
            {
                dirStructure = dirStructure with { PresenceCounts = counts };
                Layout.SetSubtitle($"{allPeopleCount:N0} people · {PresenceCounts.Online:N0} online");
            }
            if (!string.IsNullOrEmpty(presenceFilter) || selectedSort == "status-asc") await Refresh();
            else StateHasChanged();
        });
    }

    private void OnConnectionStateChanged() => _ = InvokeAsync(StateHasChanged);
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        await JS.InvokeVoidAsync("ipop.icons");
        await SyncMobileDetailAsync();
        if (!Phone.IsPhone) { await SyncDepartmentSheet(); await SyncDesk(); }
        if (Phone.IsPhone && !phoneLoaded && !phoneLoading) await LoadPhonePeople();
    }

    // ── Phone layout (<= 767px): the profile sheet is a full-screen detail; phone Back closes it.
    //    `selected` is set from many click handlers, so history is synced after render. ──
    private DotNetObjectReference<Directory>? _selfRef;
    private bool _mobileDetailPushed;

    private async Task SyncMobileDetailAsync()
    {
        try
        {
            if (selected is not null && !_mobileDetailPushed)
            {
                _selfRef ??= DotNetObjectReference.Create(this);
                _mobileDetailPushed = await JS.InvokeAsync<bool>("ipop.mobile.pushDetail", _selfRef, nameof(MobileBack));
            }
            else if (selected is null && _mobileDetailPushed)
            {
                _mobileDetailPushed = false;
                await JS.InvokeVoidAsync("ipop.mobile.popDetail");
            }
        }
        catch (JSException) { }
    }

    [JSInvokable]
    public Task MobileBack() => InvokeAsync(() =>
    {
        _mobileDetailPushed = false; // the browser already popped the entry
        selected = null;
        StateHasChanged();
    });

    public void Dispose()
    {
        Phone.Changed -= PhoneChanged; phoneGeneration++; disposed = true; requestGeneration++; favoriteGeneration++;
        _ = JS.InvokeVoidAsync("ipop.mobile.clearDetail").AsTask().ContinueWith(_ => { });
        _selfRef?.Dispose();
        Nav.LocationChanged -= OnLocationChanged; Layout.SearchChanged -= OnSearchChanged; Auth.PresenceChangedById -= OnPresenceChanged;
        searchWait?.Cancel(); _ = CleanupDesk();
        _presenceRefresh?.Cancel(); Auth.DirectoryChanged -= OnDirectoryChanged; Auth.MeChanged -= OnAccountChanged; _ = CleanupSheet();
        Auth.ConnectionStateChanged -= OnConnectionStateChanged; Favorites.Changed -= OnFavoritesChanged;
    }
}
