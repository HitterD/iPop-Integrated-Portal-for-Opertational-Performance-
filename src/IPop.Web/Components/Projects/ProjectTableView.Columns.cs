using IPop.Application.Projects;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace IPop.Web.Components.Projects;

// Projects v2 Table, part 2: columns. Order, hidden columns and widths are a local preference per user and project
// (localStorage, key = PrefKey); the rules live in ProjectTableColumns and the pointer work in js/projects-table-cols.js.
public partial class ProjectTableView
{
    private TableColumnPrefs prefs = new();
    private string? loadedPrefKey;
    private List<TableColumn>? renderCols;
    private string? renderTemplate;
    private ElementReference rootRef;
    private bool colsReady;
    private string? openColMenu;
    private Guid? openColMenuGroup;

    private List<TableColumn> Cols => renderCols ?? ProjectTableColumns.Visible(Fields, prefs);
    private string ColumnsStyle => renderTemplate ?? ProjectTableColumns.Template(Cols, prefs);

    /// Every column in display order, for the toolbar's Hide menu.
    public IReadOnlyList<TableColumn> AllColumns => ProjectTableColumns.Ordered(Fields, prefs);
    public int HiddenColumnCount => AllColumns.Count(c => ProjectTableColumns.IsHidden(prefs, c.Key));
    public bool IsColumnHidden(string key) => ProjectTableColumns.IsHidden(prefs, key);

    public async Task ToggleColumnAsync(string key)
    {
        await ToggleColumn(key);
        StateHasChanged();
    }

    private async Task LoadPrefsAsync()
    {
        if (PrefKey == loadedPrefKey) return;
        loadedPrefKey = PrefKey;
        prefs = new TableColumnPrefs();
        if (string.IsNullOrEmpty(PrefKey)) return;
        try
        {
            var raw = await JS.InvokeAsync<string?>("ipop.prefGet", PrefKey);
            if (raw is null && !string.IsNullOrEmpty(LegacyPrefKey))
            {
                raw = await JS.InvokeAsync<string?>("ipop.prefGet", LegacyPrefKey);
                if (raw is not null) await JS.InvokeVoidAsync("ipop.prefSet", PrefKey, raw);   // moved to the user-id key
            }
            prefs = ProjectTableColumns.Parse(raw);
        }
        catch { /* corrupt or unavailable storage: fall back to defaults */ }
    }

    private async Task SavePrefsAsync()
    {
        if (string.IsNullOrEmpty(PrefKey)) return;
        try { await JS.InvokeVoidAsync("ipop.prefSet", PrefKey, ProjectTableColumns.Serialize(prefs)); } catch { }
    }

    private async Task ToggleColumn(string key)
    {
        if (ProjectTableColumns.IsLocked(key)) return;
        if (!prefs.Hidden.Remove(key)) prefs.Hidden.Add(key);
        await SavePrefsAsync();
    }

    /// Column menu (head cell): Move left / Move right / Reset width / Hide column. Local view prefs, so Viewers keep them too.
    private void ToggleColMenu(Guid groupId, string key)
    {
        var same = openColMenu == key && openColMenuGroup == groupId;
        CloseAllPopovers();
        if (!same) { openColMenu = key; openColMenuGroup = groupId; }
    }

    private async Task MoveColumn(string key, int delta)
    {
        CloseAllPopovers();
        if (ProjectTableColumns.Move(Fields, prefs, key, delta)) await SavePrefsAsync();
    }

    private async Task HideColumn(string key)
    {
        CloseAllPopovers();
        if (ProjectTableColumns.IsLocked(key)) return;
        prefs.Hidden.Add(key);
        await SavePrefsAsync();
    }

    private async Task ResetWidth(string key)
    {
        CloseAllPopovers();
        if (prefs.Widths.Remove(key)) await SavePrefsAsync();
    }

    private async Task ResizeByKey(string key, KeyboardEventArgs e)
    {
        var step = e.Key switch { "ArrowLeft" => -16, "ArrowRight" => 16, _ => 0 };
        if (step == 0) return;
        var def = Cols.FirstOrDefault(c => c.Key == key)?.DefaultPx ?? 140;
        var current = prefs.Widths.TryGetValue(key, out var w) ? w : def;
        prefs.Widths[key] = ProjectTableColumns.Clamp(current + step);
        await SavePrefsAsync();
    }

    /// Resize drag ends (js/projects-table-cols.js): the only .NET call of a resize, so pointer moves never render the table.
    [JSInvokable]
    public async Task ColumnResized(string key, int width)
    {
        if (!Cols.Any(c => c.Key == key)) return;
        prefs.Widths[key] = ProjectTableColumns.Clamp(width);
        StateHasChanged();
        await SavePrefsAsync();
    }

    /// Column drag ends over another head cell (grip in the head cell); the order is saved and the table redrawn.
    [JSInvokable]
    public async Task ColumnMoved(string key, string target, bool after)
    {
        if (!ProjectTableColumns.Place(ProjectTableColumns.Ordered(Fields, prefs), prefs, key, target, after)) return;
        StateHasChanged();
        await SavePrefsAsync();
    }
}
