using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Directory
{
    private string phoneTab = "people", phoneQuery = "", phoneScope = "All";
    private bool phoneOptions, phoneDepartmentDetail, phoneLoading, phoneLoadingMore, phoneLoaded, phoneLoadError, phoneSelecting;
    private List<Employee> phonePeople = [];
    /// The company total while the list on screen holds fewer people (a page kept failing); 0 = complete.
    private int phoneExpected;
    private static readonly TimeSpan PhoneRetryDelay = TimeSpan.FromSeconds(1);
    private int phoneGeneration, phoneBulkGeneration;
    private static readonly IReadOnlyList<IPop.Web.Components.Phone.SegmentItem> phoneTabs = [new("people", "People"), new("departments", "Departments")];
    // The markup reads the list several times per render; filtering 5,000+ people once per render is enough.
    private List<Employee>? phoneFiltered;
    protected override bool ShouldRender() { phoneFiltered = null; return true; }
    private IReadOnlyList<Employee> PhonePeople => !favOnly && presenceFilter.Length == 0 && phoneQuery.Trim().Length == 0 ? phonePeople : phoneFiltered ??= FilterPhonePeople();
    private List<Employee> FilterPhonePeople()
    {
        var query = phoneQuery.Trim();
        return phonePeople.Where(p =>
            (!favOnly || p.UserId is { } id && Favorites.IsFavorite(id)) &&
            (presenceFilter.Length == 0 || p.Status == presenceFilter) &&
            (query.Length == 0 || $"{p.Name} {p.Department} {p.Section} {p.Site} {p.Extension}".Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();
    }
    private IEnumerable<DirectoryNavNode> PhoneMatches => phoneQuery.Trim().Length == 0 ? [] : navigation.Nodes.Where(n => n.Count > 0 && n.Name.Contains(phoneQuery.Trim(), StringComparison.OrdinalIgnoreCase));
    private IEnumerable<DirectoryNavNode> PhoneNodes => PhoneMatches.Where(n => phoneScope switch { "Sites" => n.Kind == "site", "Departments" => n.Kind != "site", _ => true });
    private int PhoneScopeCount(string scope) => scope switch { "People" => PhonePeople.Count, "Departments" => PhoneMatches.Count(n => n.Kind != "site"), "Sites" => PhoneMatches.Count(n => n.Kind == "site"), _ => PhonePeople.Count + PhoneMatches.Count() };
    private void PhoneChanged() => _ = InvokeAsync(StateHasChanged);
    private void PhoneSearch(ChangeEventArgs e) { phoneQuery = e.Value?.ToString() ?? ""; phoneScope = "All"; }
    private void ClearPhoneSearch() { phoneQuery = ""; phoneScope = "All"; }
    private void SetPhoneTab(string tab) { phoneTab = tab; phoneQuery = ""; phoneScope = "All"; }
    private void SetPhonePresence(string status) { presenceFilter = status; phoneOptions = false; }
    private async Task PhoneJump(string letter) => await JS.InvokeVoidAsync("ipop.phone.directoryJump", letter);
    private const string PhoneCacheKey = "directory-phone-people";
    private async Task LoadPhonePeople()
    {
        phoneLoadError = false; phoneLoaded = true; phoneExpected = 0;
        var generation = ++phoneGeneration; var account = Auth.Me?.Nik;
        // Last list seen this session first (memory only: ~2 MB of people never goes to localStorage),
        // so moving between tabs is instant; skeleton rows only on the very first visit.
        if (phonePeople.Count == 0 && Cache.Peek<List<Employee>>(PhoneCacheKey) is { Count: > 0 } cached) phonePeople = cached;
        phoneLoading = phonePeople.Count == 0;
        // Paint the cached list (or the skeleton) now, before the first network round-trip.
        await InvokeAsync(StateHasChanged);
        try
        {
            // First screenful at once (≈50 KB), then the rest in the background: the full list is ≈2 MB,
            // slow on mobile data, and "Loading people…" stayed up until all of it arrived.
            var first = await Auth.GetAsync<DirectoryPageDto>("/api/directory/employees?page=1&pageSize=120&sort=name");
            if (disposed || generation != phoneGeneration || account != Auth.Me?.Nik) return;
            if (first is null) { phoneLoadError = true; return; }
            var firstPage = first.Items.Select(Map).DistinctBy(p => p.Key).ToList();
            // Keep a fuller cached list on screen while the rest downloads instead of shrinking it to 120.
            if (phonePeople.Count <= firstPage.Count) phonePeople = firstPage;
            // Remember at least this screenful: leaving before the full list arrives must not cost the next visit.
            if ((Cache.Peek<List<Employee>>(PhoneCacheKey)?.Count ?? 0) < firstPage.Count) Cache.Put(PhoneCacheKey, firstPage);
            if (firstPage.Count >= first.Total || first.Items.Length == 0) { phonePeople = firstPage; Cache.Put(PhoneCacheKey, phonePeople); return; }
            phoneLoading = false;
            phoneLoadingMore = true;
            await InvokeAsync(StateHasChanged);
            // Small pages: reading one 3 MB answer froze a phone for seconds, taps and typing included.
            var all = await DirectoryMemberFetch.LoadAllAsync(
                page => Auth.GetAsync<DirectoryPageDto>($"/api/directory/employees?page={page}&pageSize=500&sort=name"),
                () => !disposed && generation == phoneGeneration && account == Auth.Me?.Nik, PhoneRetryDelay);
            if (all is not { } download) return;
            var loaded = download.Items.Select(Map).DistinctBy(p => p.Key).ToList();
            // Incomplete: show what arrived, but never swap a fuller cached list for a shorter one.
            if (download.Complete || loaded.Count > phonePeople.Count) phonePeople = loaded;
            if (!download.Complete && phonePeople.Count < first.Total) phoneExpected = first.Total;
            if (download.Complete || phonePeople.Count > (Cache.Peek<List<Employee>>(PhoneCacheKey)?.Count ?? 0)) Cache.Put(PhoneCacheKey, phonePeople);
        }
        finally { if (generation == phoneGeneration) { phoneLoading = false; phoneLoadingMore = false; await InvokeAsync(StateHasChanged); } }
    }
    private async Task OpenPhoneDepartment(DirectoryNavNode node)
    {
        phoneQuery = ""; phoneScope = "All";
        await SelectOccurrence(node); phoneDepartmentDetail = true;
    }
    private void ClosePhoneDepartment() { phoneBulkGeneration++; phoneDepartmentDetail = false; phoneTab = "departments"; }
    private async Task PhoneDepartmentAction(string action)
    {
        // Freeze the scope and account for the entire paged action. A new action, selection,
        // account transition or page disposal invalidates any response already in flight.
        var account = Auth.Me?.Nik;
        var selectedKey = navigation.SelectedKey;
        var selectedScope = SelectionParam;
        var selectedName = selection?.Name;
        var generation = ++phoneBulkGeneration;
        bool IsCurrent() => !disposed && account is not null && account == Auth.Me?.Nik
            && generation == phoneBulkGeneration && selectedKey == navigation.SelectedKey
            && selectedScope == SelectionParam && phoneDepartmentDetail;
        var members = await DirectoryMemberFetch.LoadAsync(
            page => Auth.GetAsync<DirectoryPageDto>($"/api/directory/employees?{selectedScope}&page={page}&pageSize=5000"), IsCurrent);
        if (!IsCurrent()) return;
        if (members is null) { Toasts.Show("Could not load all members.", ToastKind.Error); return; }
        if (members.Count == 0) return;
        // members are Employee keys (user ids); Chat's group link drops "me" by NIK only, so it is dropped here.
        var tokens = PLinks.Tokens((action == "chat" ? members.Where(k => !IsMe(k)) : members)
            .Select(k => Guid.TryParse(k, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty));
        if (!IsCurrent()) return;
        Nav.NavigateTo(action switch { "chat" => $"/chat?new=group&members={tokens}", "mail" => $"/mail?compose=1&to={tokens}", _ => CalLinks.NewMeeting(niks: members, from: $"Meeting with {selectedName}") });
    }
}
