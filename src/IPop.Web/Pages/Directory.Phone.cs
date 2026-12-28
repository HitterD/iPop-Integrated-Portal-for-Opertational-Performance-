using IPop.Application;
using IPop.Web.Components.Phone.Directory;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

/// Directory on a phone: the whole company is downloaded once and searched here by the same rules as the server
/// (DirectoryMatch), so typing never waits for the network.
public partial class Directory
{
    private string phoneQuery = "", phoneShown = "";
    private bool phoneBusy, phoneFocused, phoneFix, orgOpen, moreOpen, phoneLoading, phoneLoadingMore, phoneLoaded, phoneLoadError;
    private DirectoryNavNode? phoneNode;
    private List<Employee> phonePeople = [], fixPeople = [];
    /// The company total while the list on screen holds fewer people (a page kept failing); 0 = complete.
    private int phoneExpected;
    private static readonly TimeSpan PhoneRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PhoneSearchPause = TimeSpan.FromMilliseconds(80);
    private int phoneGeneration, phoneFixGeneration;
    private bool phoneFixLoading, phoneFixError;
    private CancellationTokenSource? phoneWait;
    private DirectoryScreen? phoneScreen;
    private IJSObjectReference? phoneModule;
    private readonly Dictionary<string, DirectoryMatch.Facts> phoneFacts = new(StringComparer.Ordinal);

    private sealed class PhoneView(List<Employee> people, List<PeoplePhone.Section>? sections, int total, bool fuzzy)
    {
        public List<Employee> People { get; } = people;
        public List<PeoplePhone.Section>? Sections { get; } = sections;
        public int Total { get; } = total;
        public bool Fuzzy { get; } = fuzzy;
        public IEnumerable<Employee> All => Sections is null ? People : Sections.SelectMany(s => s.People);

        /// A presence change keeps the order on screen: only that person's row is swapped.
        public void Replace(Employee now)
        {
            foreach (var list in Sections is null ? [People] : Sections.Select(s => (List<Employee>)s.People))
                if (list.FindIndex(p => p.UserId == now.UserId) is >= 0 and var i) list[i] = now;
        }
    }

    /// The question the list answers: the rows are redrawn from the top only when this changes.
    private string PhoneScope => $"{phoneShown}|{phoneNode?.Key}|{presenceFilter}|{favOnly}|{phoneFix}";

    private PhoneView? view;
    private (string, string?, string, bool, bool, List<Employee>, int) viewKey;

    /// What the list shows now; built again only when something that decides it changes.
    private PhoneView View
    {
        get
        {
            var key = (phoneShown, phoneNode?.Key, presenceFilter, favOnly, phoneFix, phoneFix ? fixPeople : phonePeople,
                favOnly ? favoritePeople.Count : 0);
            if (view is null || key != viewKey) { view = BuildView(); viewKey = key; }
            return view;
        }
    }

    private PhoneView BuildView()
    {
        IEnumerable<Employee> source = phoneFix ? fixPeople : phonePeople;
        if (!phoneFix && presenceFilter.Length > 0) source = source.Where(p => p.Status == presenceFilter);
        if (!phoneFix && favOnly) source = source.Where(IsFav);
        var inUnit = !phoneFix && phoneNode is not null ? Member(phoneNode) : null;
        if (phoneShown.Length == 0)
        {
            if (inUnit is not null) source = source.Where(inUnit);
            // Everyone: the very list the download fills, so presence updates show without copying 5,000 people.
            var list = ReferenceEquals(source, phonePeople) ? phonePeople : source.ToList();
            return new(list, null, list.Count, false);
        }
        var (hits, fuzzy) = DirectoryMatch.Find(source, FactsOf, phoneShown);
        // A stable sort: people with the same rank stay in the list's name order.
        var ranked = hits.OrderByDescending(h => h.Score + (h.Item.Status == "off" ? 0 : 0.5)).Select(h => h.Item).ToList();
        if (inUnit is null || ranked.Count == 0) return new(ranked, null, ranked.Count, fuzzy);
        // Searching inside a unit: its people first (also when that is nobody), then everyone else, if anyone.
        List<PeoplePhone.Section> sections = [new($"In {phoneNode!.Name}", ranked.Where(inUnit).ToList())];
        var others = ranked.Where(p => !inUnit(p)).ToList();
        if (others.Count > 0) sections.Add(new("Other departments", others));
        return new(ranked, sections, ranked.Count, fuzzy);
    }

    /// The same people the server's site / department (with sub-departments) / section filter would list.
    private Func<Employee, bool> Member(DirectoryNavNode node)
    {
        if (node.Kind == "site") return p => p.SiteCode == node.SiteCode;
        if (node.Kind == "div") return p => p.SiteCode == node.SiteCode && p.DivisionCode == node.Code;
        var codes = navigation.Nodes.Where(n => n.Kind == "dept" && (n.Key == node.Key || n.Key.StartsWith(node.Key + "/", StringComparison.Ordinal)))
            .Select(n => n.Code).ToHashSet();
        return p => p.SiteCode == node.SiteCode && p.DepartmentCode is { } code && codes.Contains(code);
    }

    private DirectoryMatch.Facts FactsOf(Employee p)
    {
        if (!phoneFacts.TryGetValue(p.Key, out var facts))
            phoneFacts[p.Key] = facts = DirectoryMatch.Facts.Of(p.Name, p.HasExtension ? p.Extension : null, p.Department, p.Section, p.Site, p.Email,
                p.Nik, p.Position == "—" ? null : p.Position);
        return facts;
    }

    /// Prepare the searchable text a few hundred people at a time, so the first letter typed does not wait for it.
    private async Task WarmFacts()
    {
        var people = phonePeople;
        for (var from = 0; from < people.Count && ReferenceEquals(people, phonePeople) && !disposed; from += 400)
        {
            foreach (var p in people.Skip(from).Take(400)) FactsOf(p);
            await Task.Delay(1);
        }
    }

    private async Task PhoneSearch(ChangeEventArgs e)
    {
        phoneQuery = e.Value?.ToString() ?? "";
        phoneWait?.Cancel();
        var wait = phoneWait = new CancellationTokenSource();
        if (phoneQuery.Trim().Length == 0) { phoneShown = ""; phoneBusy = false; await PhoneTop(); return; }
        phoneBusy = true;
        try { await Task.Delay(PhoneSearchPause, wait.Token); } catch (OperationCanceledException) { return; }
        phoneShown = phoneQuery.Trim();
        phoneBusy = false;
        await PhoneTop();
    }

    private async Task ClearPhoneSearch()
    {
        phoneWait?.Cancel();
        phoneQuery = phoneShown = "";
        phoneBusy = phoneFocused = false;
        await PhoneTop();
    }

    private void PhoneFocus() => phoneFocused = true;

    /// The header comes back a moment after the box loses focus: at once, it would move the button being tapped.
    private async Task PhoneBlur()
    {
        var typed = phoneWait;
        await Task.Delay(200);
        // Typing again in the meantime means the box has the focus back.
        if (ReferenceEquals(typed, phoneWait) && phoneQuery.Length == 0) phoneFocused = false;
    }

    private async Task PhoneStatus(string status)
    {
        presenceFilter = status;
        phoneFix = false;
        await PhoneTop();
    }

    /// Admin: the accounts that are not a person come from the server (they are not in the phone's list).
    private async Task PhoneDataFix()
    {
        phoneFix = true;
        presenceFilter = "";
        EndSelecting();
        var generation = ++phoneFixGeneration;
        phoneFixLoading = true; phoneFixError = false;
        await PhoneTop();
        var page = await Auth.GetAsync<DirectoryPageDto>("/api/directory/employees?dataFix=true&pageSize=500");
        // Another chip was tapped meanwhile: this answer must not move the list the reader is on now.
        if (generation != phoneFixGeneration) return;
        phoneFixLoading = false;
        if (page is null) { phoneFixError = true; return; }
        fixPeople = page.Items.Select(Map).ToList();
        if (phoneFix) await PhoneTop();
    }

    private async Task PickUnit(DirectoryNavNode? node)
    {
        phoneNode = node;
        orgOpen = false;
        navigation.Search = "";
        phoneFix = false;
        selectedPeople.Clear();
        await PhoneTop();
    }

    private void OpenOrganization()
    {
        navigation.Search = "";
        orgOpen = true;
    }

    private void PhoneOpen(Employee person)
    {
        if (phoneFix) { Nav.NavigateTo($"/admin/users?q={Uri.EscapeDataString(person.Name)}"); return; }
        moreOpen = false;
        selected = person;
    }

    /// "See all N people" on a profile: the list becomes that person's section (or department).
    private async Task PhoneUnitOf(Employee person)
    {
        var node = navigation.Nodes.FirstOrDefault(n => n.Kind == "div" && n.Code == person.DivisionCode && n.SiteCode == person.SiteCode)
            ?? navigation.Nodes.FirstOrDefault(n => n.Kind == "dept" && n.Code == person.DepartmentCode && n.SiteCode == person.SiteCode);
        if (node is null) return;
        selected = null;
        await ClearPhoneSearch();
        await PickUnit(node);
    }

    private void PhoneSelectAll()
    {
        if (selectedPeople.Count > 0) selectedPeople.Clear();
        else foreach (var person in View.All) selectedPeople[person.Key] = person;
    }

    private async Task ShowAllFavorites()
    {
        favOnly = true;
        await PhoneTop();
    }

    private async Task ClearPhoneFilters()
    {
        phoneNode = null;
        presenceFilter = "";
        favOnly = phoneFix = false;
        await PhoneTop();
    }

    private async Task PhoneTop()
    {
        if (phoneModule is null) return;
        try { await phoneModule.InvokeVoidAsync("top"); }
        catch (JSException) { }
    }

    /// The rail, the keyboard and the bars (js/directory-phone.js); taken down when the layout is no longer a phone.
    private async Task SyncPhone()
    {
        try
        {
            if (!Phone.IsPhone) { await CleanupPhone(); return; }
            phoneModule ??= await JS.InvokeAsync<IJSObjectReference>("import", "./js/directory-phone.js?v=20261223-rail2");
            if (disposed) { await CleanupPhone(); return; }
            if (phoneScreen is not null) await phoneModule.InvokeVoidAsync("sync", phoneScreen.Root, phoneFocused || phoneQuery.Length > 0, Selecting);
        }
        catch (JSException) { }
    }

    private async Task CleanupPhone()
    {
        var module = phoneModule;
        phoneModule = null;
        if (module is null) return;
        try { await module.InvokeVoidAsync("stop"); await module.DisposeAsync(); }
        catch (JSException) { }
        catch (JSDisconnectedException) { }
    }

    private void PhoneChanged() => _ = InvokeAsync(StateHasChanged);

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
        finally
        {
            if (generation == phoneGeneration)
            {
                phoneLoading = false; phoneLoadingMore = false;
                phoneFacts.Clear();
                await InvokeAsync(StateHasChanged);
                _ = InvokeAsync(WarmFacts);
            }
        }
    }
}
