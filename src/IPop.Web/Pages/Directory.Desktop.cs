using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

/// Directory desktop: select mode, the row menu and offline-call question, "Data to fix", endless scrolling and keys
/// (js/directory-desk.js).
public partial class Directory
{
    private bool selectMode, dataFix, searching, loadingMore;
    private Popover? pop;
    /// The query and marks of the rows on screen: the typed text runs ahead of the results.
    private string? shownQ;
    private bool shownFuzzy;
    private int? shownInScope;
    private ElementReference scroller;
    private IJSObjectReference? deskModule;
    private DotNetObjectReference<Directory>? deskRef;

    private sealed record Popover(string Kind, string Anchor, Employee Person);
    /// A person, or a heading above one; Key is unique in the list (two units may share a name).
    private sealed record Entry(string Key, Employee? Person, string? Heading = null, int Count = 0);

    private bool Selecting => selectMode || selectedPeople.Count > 0;
    private bool AllShownSelected => people.Count > 0 && people.All(p => selectedPeople.ContainsKey(p.Key));
    private bool HasFilters => selection is not null || presenceFilter.Length > 0 || favOnly || dataFix;
    private bool ShowQuick => shownQ is null && searchQ is null && !HasFilters && !loading;

    private IEnumerable<(string Status, string Label, int Count)> StatusTabs =>
    [
        ("", "All", PresenceCounts.All), ("on", "Online", PresenceCounts.Online), ("busy", "Busy", PresenceCounts.Busy),
        ("away", "Away", PresenceCounts.Away), ("off", "Offline", PresenceCounts.Offline),
    ];

    private string ListTitle => dataFix ? "Data to fix" : favOnly ? "Favorites" : shownQ is not null ? "Results" : selection?.Name ?? "All people";

    private string SelectionPath => navigation.Selected is { } node && navigation.Path(node).SkipLast(1).ToList() is { Count: > 0 } above
        ? string.Join(" › ", above.Select(n => n.Name)) : "Site";

    /// The filter label next to the title. Under the unit's own name it says where the unit is; under any other title
    /// ("Results", "Favorites") it names the chosen unit, with the full path on hover.
    private bool TitleIsUnit => !dataFix && !favOnly && shownQ is null;
    private string FilterLabel => TitleIsUnit ? SelectionPath : selection?.Name ?? "";
    private string FilterHint => TitleIsUnit || navigation.Selected is not { } node ? FilterLabel
        : string.Join(" › ", navigation.Path(node).Select(n => n.Name));

    private string EmptyTitle => loadError ?? (shownQ is not null ? $"No one matches “{shownQ}”" : favOnly ? "No favorites yet"
        : dataFix ? "Nothing to fix" : "No one here right now");

    private string EmptyText => loadError is not null ? "Check your connection and try again."
        : shownQ is not null ? "Check the spelling, or search by extension or department." + (HasFilters ? " Filters are still on." : "")
        : favOnly ? "Star someone to keep them here." : dataFix ? "Every account is a person." : "Try another status or department.";

    /// The loaded people with their headings: searching inside a unit lists that unit first; browsing a unit groups it by section.
    private IEnumerable<Entry> Rows()
    {
        if (shownInScope is { } inScope && selection is not null)
        {
            yield return new("in", null, $"In {selection.Name}", inScope);
            for (var i = 0; i < people.Count; i++)
            {
                if (i == inScope) yield return new("other", null, "Other departments", total - inScope);
                yield return new(people[i].Key, people[i]);
            }
            if (inScope == people.Count && total > inScope) yield return new("other", null, "Other departments", total - inScope);
            yield break;
        }
        string? unit = null;
        var first = true;
        foreach (var person in people)
        {
            if (selection is not null && shownQ is null && (first || person.UnitKey != unit))
                yield return new($"unit-{person.Key}", null, GroupLabel(person), GroupLoaded(person));
            unit = person.UnitKey;
            first = false;
            yield return new(person.Key, person);
        }
    }

    private bool IsFav(Employee person) => person.UserId is { } id && Favorites.IsFavorite(id);

    private void OpenPerson(Employee person)
    {
        pop = null;
        if (Selecting) TogglePersonSelection(person);
        else selected = person;
    }

    private void CloseProfile() => selected = null;

    private void EndSelecting()
    {
        selectMode = false;
        selectedPeople.Clear();
    }

    /// Calling someone who is offline first asks: send a chat, or call anyway.
    private async Task CallPerson(Employee person, string anchor)
    {
        if (person.Status == "off") { pop = pop?.Anchor == anchor ? null : new("call", anchor, person); return; }
        pop = null;
        await StartCallWith(person.Key);
    }

    private void OpenMenu(Employee person)
    {
        var anchor = $"menu-{person.Key}";
        pop = pop?.Anchor == anchor ? null : new("menu", anchor, person);
    }

    private async Task PickFromPopover(string action)
    {
        if (pop is not { Person: var person }) return;
        pop = null;
        switch (action)
        {
            case "chat": OpenChatWith(person.Key); break;
            case "callnow": await StartCallWith(person.Key); break;
            case "mail": OpenMailWith(person.Key); break;
            case "meet": Nav.NavigateTo(MeetingUrl(person)); break;
            case "calendar": Nav.NavigateTo(CalendarUrl(person)); break;
            case "open": selected = person; break;
            case "copy":
                try
                {
                    await JS.InvokeVoidAsync("navigator.clipboard.writeText", person.Extension);
                    Toasts.Show($"Copied ext. {person.Extension}", ToastKind.Success);
                }
                catch (JSException) { Toasts.Show("Could not copy to the clipboard.", ToastKind.Error); }
                break;
        }
    }

    private void BulkSchedule()
    {
        var ids = selectedPeople.Values.Select(p => p.UserId).OfType<Guid>().ToList();
        if (ids.Count > 0) Nav.NavigateTo(CalLinks.NewMeeting(userIds: ids, from: ids.Count == 1 ? $"Meeting with {selectedPeople.Values.First().Name}" : $"Meeting with {ids.Count} people"));
    }

    private async Task ToggleDataFix()
    {
        dataFix = !dataFix;
        EndSelecting();
        selected = null;
        await Reload(1, replace: true);
    }

    private void ClearSearch() => Layout.SetSearch("");

    private async Task ClearFilters()
    {
        navigation.SelectedKey = null; selection = null; presenceFilter = ""; favOnly = false; dataFix = false;
        await SaveNavigation();
        await Reload(1, replace: true);
    }

    /// "See all N people": select the person's section (or department) in the tree.
    private async Task ShowUnitOf(Employee person)
    {
        var node = navigation.Nodes.FirstOrDefault(n => n.Kind == "div" && n.Code == person.DivisionCode && n.SiteCode == person.SiteCode)
            ?? navigation.Nodes.FirstOrDefault(n => n.Kind == "dept" && n.Code == person.DepartmentCode && n.SiteCode == person.SiteCode);
        if (node is null) return;
        selected = null;
        for (var parent = node.ParentKey; parent is not null; parent = navigation.Nodes.FirstOrDefault(n => n.Key == parent)?.ParentKey)
            navigation.Expanded.Add(parent);
        Layout.SetSearch("");
        await SelectOccurrence(node);
    }

    /// Next page when the end of the list comes near.
    [JSInvokable]
    public Task LoadNext() => InvokeAsync(async () =>
    {
        if (loadingMore || loading || searching || page >= TotalPages) return;
        loadingMore = true;
        try { await Reload(page + 1, replace: false); }
        finally { loadingMore = false; }
        StateHasChanged();
    });

    /// Escape closes, one at a time: the menu, the profile, select mode.
    [JSInvokable]
    public Task OnEscape() => InvokeAsync(() =>
    {
        if (pop is not null) pop = null;
        else if (selected is not null) selected = null;
        else if (Selecting) EndSelecting();
        else return;
        StateHasChanged();
    });

    [JSInvokable]
    public Task ClosePopover() => InvokeAsync(() => { pop = null; StateHasChanged(); });

    private async Task SyncDesk()
    {
        try
        {
            deskModule ??= await JS.InvokeAsync<IJSObjectReference>("import", "./js/directory-desk.js?v=20261222-desk");
            if (disposed) { await CleanupDesk(); return; }
            deskRef ??= DotNetObjectReference.Create(this);
            // After a failed page the list waits for Retry instead of asking again on every render.
            await deskModule.InvokeVoidAsync("sync", deskRef, scroller, !loading && !loadingMore && loadError is null && page < TotalPages);
        }
        catch (JSException) { }
    }

    private async Task ScrollListToTop()
    {
        if (deskModule is null) return;
        try { await deskModule.InvokeVoidAsync("top", scroller); }
        catch (JSException) { }
    }

    private async Task CleanupDesk()
    {
        var module = deskModule;
        deskModule = null;
        if (module is not null)
        {
            try { await module.InvokeVoidAsync("stop"); await module.DisposeAsync(); }
            catch (JSException) { }
            catch (JSDisconnectedException) { }
        }
        deskRef?.Dispose();
        deskRef = null;
    }
}
