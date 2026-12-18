using System.Text.Json;
using IPop.Application.Projects;

namespace IPop.Web.Components.Projects;

/// <summary>One Table column. <see cref="Key"/> is a built-in name or <c>f-{fieldId}</c>.</summary>
public sealed record TableColumn(string Key, string Label, int DefaultPx, bool Flex, bool Locked, ProjectFieldDto? Field)
{
    public bool IsField => Field is not null;
    public bool IsTask => Key == ProjectTableColumns.Task;
}

/// <summary>The per-user, per-project column preference: order, hidden columns and widths (px).</summary>
public sealed class TableColumnPrefs
{
    public List<string> Order { get; set; } = [];
    public HashSet<string> Hidden { get; set; } = [];
    public Dictionary<string, int> Widths { get; set; } = [];
}

/// <summary>
/// Column order, visibility and widths for the Projects Table. Pure functions over the field list and a
/// <see cref="TableColumnPrefs"/>, so the rules (Task first and always shown, Status always shown, hidden columns
/// are skipped by Move) are testable without a browser.
/// </summary>
public static class ProjectTableColumns
{
    public const string Task = "task", Owner = "owner", Status = "status", Due = "due", Timeline = "timeline", Priority = "priority", Progress = "progress";
    public const int MinWidth = 60, MaxWidth = 600, EdgePx = 6, SelectPx = 34, PlusPx = 56;

    private static readonly TableColumn[] BuiltIns =
    [
        new(Task, "Task", 240, true, true, null), new(Owner, "Owner", 92, false, false, null),
        new(Status, "Status", 132, false, true, null), new(Due, "Due", 104, false, false, null),
        new(Timeline, "Timeline", 150, false, false, null), new(Priority, "Priority", 84, false, false, null),
        new(Progress, "Progress", 112, false, false, null),
    ];

    public static string FieldKey(Guid fieldId) => "f-" + fieldId.ToString("D");
    public static bool IsLocked(string key) => key is Task or Status;
    public static int Clamp(int px) => Math.Clamp(px, MinWidth, MaxWidth);

    /// All columns in display order (hidden ones included): saved order first, anything new after it, Task always first.
    public static List<TableColumn> Ordered(IEnumerable<ProjectFieldDto> fields, TableColumnPrefs prefs)
    {
        var all = BuiltIns.Concat(fields.OrderBy(f => f.SortOrder).Select(f => new TableColumn(FieldKey(f.Id), f.Name, 120, true, false, f)))
            .ToDictionary(c => c.Key);
        var keys = prefs.Order.Where(all.ContainsKey).Distinct().ToList();
        keys.AddRange(all.Keys.Where(k => !keys.Contains(k)));
        keys.Remove(Task);
        keys.Insert(0, Task);
        return keys.Select(k => all[k]).ToList();
    }

    public static bool IsHidden(TableColumnPrefs prefs, string key) => !IsLocked(key) && prefs.Hidden.Contains(key);

    public static List<TableColumn> Visible(IEnumerable<ProjectFieldDto> fields, TableColumnPrefs prefs) =>
        Ordered(fields, prefs).Where(c => !IsHidden(prefs, c.Key)).ToList();

    /// The grid-template-columns of one row: colour edge, select box, the visible columns, the "+" column.
    /// Each width reads <c>--pv2cw-{key}</c> first, which the resize drag sets so pointer moves never re-render.
    /// The row's min-width adds the same variables up, so a row is never narrower than its tracks (the sticky Task
    /// cell needs that) and a resize drag keeps the rows in step without a render.
    public static string Template(IEnumerable<TableColumn> visible, TableColumnPrefs prefs)
    {
        var cols = visible.ToList();
        var tracks = new System.Text.StringBuilder().Append($"grid-template-columns: {EdgePx}px {SelectPx}px");
        var minWidth = new System.Text.StringBuilder().Append($"min-width: calc({EdgePx + SelectPx + PlusPx}px");
        foreach (var c in cols)
        {
            var saved = prefs.Widths.TryGetValue(c.Key, out var w) ? Clamp(w) : (int?)null;
            var fallback = saved is { } px ? $"{px}px" : c.Flex ? $"minmax({c.DefaultPx}px, 1fr)" : $"{c.DefaultPx}px";
            tracks.Append($" var(--pv2cw-{c.Key}, {fallback})");
            minWidth.Append($" + var(--pv2cw-{c.Key}, {saved ?? c.DefaultPx}px)");
        }
        return tracks.Append($" {PlusPx}px; ").Append(minWidth).Append(");").ToString();
    }

    /// Moves a column one visible step left (-1) or right (+1); Task and a column already at the edge stay.
    public static bool Move(IEnumerable<ProjectFieldDto> fields, TableColumnPrefs prefs, string key, int delta)
    {
        if (key == Task) return false;
        var all = Ordered(fields, prefs);
        var visible = all.Where(c => !IsHidden(prefs, c.Key)).Select(c => c.Key).ToList();
        var from = visible.IndexOf(key);
        var to = from + Math.Sign(delta);
        if (from < 0 || to < 1 || to >= visible.Count) return false;
        return Place(all, prefs, key, visible[to], after: delta > 0);
    }

    /// Drops <paramref name="key"/> before (or after) <paramref name="target"/>; nothing goes in front of Task.
    public static bool Place(IReadOnlyList<TableColumn> ordered, TableColumnPrefs prefs, string key, string target, bool after)
    {
        if (key == Task || key == target) return false;
        var keys = ordered.Select(c => c.Key).ToList();
        if (!keys.Remove(key)) return false;
        var at = keys.IndexOf(target);
        if (at < 0) return false;
        keys.Insert(Math.Max(1, after ? at + 1 : at), key);
        if (keys.SequenceEqual(ordered.Select(c => c.Key))) return false;
        prefs.Order = keys;
        return true;
    }

    // ---- storage: localStorage "projects.cols.{user}.{project}" ----

    public static string Serialize(TableColumnPrefs p) => JsonSerializer.Serialize(new
    {
        v = 2, order = p.Order, hidden = p.Hidden.Where(k => !IsLocked(k)).ToList(),
        widths = p.Widths.ToDictionary(kv => kv.Key, kv => Clamp(kv.Value)),
    });

    /// Reads the v2 shape and the older one (<c>{"Hidden":[fieldId],"Widths":{fieldId:px}}</c>, field columns only).
    public static TableColumnPrefs Parse(string? json)
    {
        var prefs = new TableColumnPrefs();
        if (string.IsNullOrWhiteSpace(json)) return prefs;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return prefs;
            var v2 = root.TryGetProperty("v", out _);
            foreach (var p in root.EnumerateObject())
            {
                if (p.Name.Equals("order", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Array)
                    prefs.Order = p.Value.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToList();
                else if (p.Name.Equals("hidden", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Array)
                    foreach (var e in p.Value.EnumerateArray())
                    {
                        var k = Key(e.GetString(), v2);
                        if (k is not null) prefs.Hidden.Add(k);
                    }
                else if (p.Name.Equals("widths", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object)
                    foreach (var w in p.Value.EnumerateObject())
                        if (Key(w.Name, v2) is { } k && w.Value.TryGetInt32(out var px)) prefs.Widths[k] = Clamp(px);
            }
        }
        catch (JsonException) { return new TableColumnPrefs(); }
        prefs.Hidden.RemoveWhere(IsLocked);
        return prefs;
    }

    private static string? Key(string? raw, bool v2) =>
        string.IsNullOrEmpty(raw) ? null : v2 ? raw : Guid.TryParse(raw, out var id) ? FieldKey(id) : null;
}
