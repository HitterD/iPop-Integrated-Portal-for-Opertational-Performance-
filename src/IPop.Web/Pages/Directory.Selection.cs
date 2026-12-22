using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

/// Directory: multi-select, bulk actions and favorites. Keys are Employee.Key (the user id, item 230); the links into
/// Chat/Mail/Calls/Calendar pass it too (step C2: every receiver on main takes a user id), so they work when the server
/// sends a non-admin no NIK.
public partial class Directory
{
    /// Selected people by Employee.Key; the row is kept so a bulk action still reaches people no longer loaded.
    private Dictionary<string, Employee> selectedPeople = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<Employee> DisplayedPeople => people;
    private IEnumerable<string> SelectedKeys => selectedPeople.Values.Select(p => p.Key);

    /// The signed-in user's own key: Chat's group link still drops "me" by NIK, which a user id never matches.
    private bool IsMe(string key) =>
        (Auth.Me?.UserId is { } me && string.Equals(key, AvatarPhotos.Key(me), StringComparison.OrdinalIgnoreCase))
        || (!string.IsNullOrEmpty(Auth.Me?.Nik) && string.Equals(key, Auth.Me.Nik, StringComparison.OrdinalIgnoreCase));

    private void TogglePersonSelection(Employee person)
    {
        if (!selectedPeople.Remove(person.Key)) selectedPeople[person.Key] = person;
    }

    private void ToggleSelectAllPeople()
    {
        if (AllShownSelected) selectedPeople.Clear();
        else foreach (var person in people) selectedPeople[person.Key] = person;
    }

    private async Task ToggleFavOnly()
    {
        favOnly = !favOnly;
        selectedPeople.Clear();
        await Reload(1, replace: true);
    }

    private void BulkMessage()
    {
        if (selectedPeople.Count == 1) OpenChatWith(selectedPeople.Values.First().Key);
        else Nav.NavigateTo("/chat");
    }

    private void BulkCreateGroup() => Nav.NavigateTo($"/chat?new=group&members={PLinks.Tokens(SelectedKeys.Where(k => !IsMe(k)))}");

    private void BulkEmail() => Nav.NavigateTo($"/mail?to={PLinks.Tokens(SelectedKeys)}&compose=1");

    /// Adds only: someone who is already a favorite stays one.
    private async Task BulkFavorite()
    {
        await Favorites.EnsureLoadedAsync();
        var added = 0;
        foreach (var id in selectedPeople.Values.Select(p => p.UserId).OfType<Guid>().ToArray())
            if (!Favorites.IsFavorite(id) && id != Auth.Me?.UserId && await Favorites.ToggleAsync(id)) added++;
        Toasts.Show(added == 1 ? "1 person added to favorites." : $"{added} people added to favorites.", ToastKind.Success);
        EndSelecting();
    }

    // Selection is always drawn from loaded rows, so the CSV is built client-side
    // rather than round-tripping keys through the filter-based export endpoint.
    private async Task BulkExport()
    {
        var rows = selectedPeople.Values.ToList();
        static string Q(string? v) => "\"" + (v ?? "").Replace("\"", "\"\"") + "\"";
        var sb = new System.Text.StringBuilder("Name,Email,Department,Section,Ext.,Status\n");
        foreach (var p in rows)
            sb.AppendLine(string.Join(",", Q(p.Name), Q(p.Email), Q(p.Department), Q(p.Section),
                Q(p.HasExtension ? p.Extension : ""), Q(p.StatusLabel)));
        var bytes = System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
        await JS.InvokeVoidAsync("ipop.download", Convert.ToBase64String(bytes), $"directory-selected-{DateTime.Now:yyyyMMdd-HHmm}.csv");
        Toasts.Show($"Exported {rows.Count} people to CSV.", ToastKind.Success);
    }

    // Kontak Prioritas: favourite cards above the grid, from the user ids saved per account. Empty = hidden.
    private List<Employee> favoritePeople = [];
    private List<Employee> FavoritePeople => favoritePeople;

    private void OnFavoritesChanged() => _ = InvokeAsync(async () =>
    {
        await LoadFavoritesAsync();
        if (favOnly) await Reload(1, replace: true);
        StateHasChanged();
    });

    private async Task LoadFavoritesAsync()
    {
        await Favorites.EnsureLoadedAsync();
        var generation = ++favoriteGeneration;
        var account = Auth.Me?.Nik;
        var loaded = new List<Employee>();
        for (var p = 1; ; p++)
        {
            var result = await Auth.GetAsync<DirectoryPageDto>($"/api/directory/employees?favorites=true&page={p}&pageSize=120");
            if (generation != favoriteGeneration || account != Auth.Me?.Nik) return;
            if (result is null) return;
            loaded.AddRange(result.Items.Select(Map));
            if (loaded.Count >= result.Total || result.Items.Length == 0) break;
        }
        favoritePeople = loaded.DistinctBy(p => p.Key).ToList();
    }

    private async Task ToggleFavorite(Employee person)
    {
        if (person.UserId is not { } id) return;
        var nowFav = await Favorites.ToggleAsync(id);
        StateHasChanged();
        // #3 star pops; #36 a new favorite's avatar arcs into the Favorites panel (only when it is on screen).
        try { await JS.InvokeVoidAsync("ipopDirMotion.favorite", person.Key, nowFav); } catch (JSException) { }
    }

    /// The profile page reads user ids (PeopleLinks.UserId) and still falls back to a NIK.
    private string ProfileUrl(Employee person) => person.UserId is { } id ? PLinks.Profile(id) : "/directory";

    /// Calendar → New meeting with this person, by user id (Calendar resolves either key).
    private string MeetingUrl(Employee person) => person.UserId is { } id
        ? CalLinks.NewMeeting(userIds: [id], from: $"Meeting with {person.Name}")
        : CalLinks.NewMeeting(niks: [person.Nik], from: $"Meeting with {person.Name}");

    /// The calendar person page and /api/calendar/* accept user ids (#99).
    private string CalendarUrl(Employee person) => person.UserId is { } id ? PLinks.Calendar(id) : "/calendar";

    internal static Employee Map(DirectoryEmployeeDto d) => new(d.Name, d.Position ?? "—", d.Nik, d.Extension ?? "—", d.Location ?? "—",
        d.Department ?? "—", d.DepartmentCode, d.Site ?? "—", d.SiteCode, d.Manager ?? "—", d.Email, d.Status,
        AvatarPalette.For(d.UserId is { } id ? AvatarPhotos.Key(id) : d.Nik), d.PhotoPath, d.ManagerNik, d.Section, d.LastSeenAt,
        d.UnitKey, d.UnitName, d.UserId, d.ManagerId, d.DivisionCode);
}
