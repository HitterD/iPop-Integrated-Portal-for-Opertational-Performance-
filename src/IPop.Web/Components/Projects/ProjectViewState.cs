using System.Text.Json;
using System.Text.Json.Nodes;

namespace IPop.Web.Components.Projects;

/// What a saved view holds (theme D2), as the page sees it. The JSON is what the server keeps (it re-checks every key):
/// filters (tab, priority, status, search, myTasks, overdue, groupId, assigneeId), Table columns (cols = the same shape as the
/// "projects.cols.{user}.{project}" preference), folded groups (collapsed {table, gantt, done}) and the Gantt zoom.
/// A part that is absent is left alone when the view is applied.
public sealed class ProjectViewState
{
    public int Tab { get; set; }
    public string Priority { get; set; } = "";
    public string Status { get; set; } = "";
    public string Search { get; set; } = "";
    public bool MyTasks { get; set; }
    public bool Overdue { get; set; }
    public Guid? GroupId { get; set; }
    public Guid? AssigneeId { get; set; }
    public TableColumnPrefs? Cols { get; set; }
    public List<Guid>? TableCollapsed { get; set; }
    public List<Guid>? GanttCollapsed { get; set; }
    public bool? DoneOpen { get; set; }
    public string? Zoom { get; set; }

    public bool HasFilters => Priority.Length > 0 || Status.Length > 0 || Search.Length > 0 || MyTasks || Overdue || GroupId is not null || AssigneeId is not null;
    public bool HasColumns => Cols is not null;
    public bool HasFolded => TableCollapsed is not null || GanttCollapsed is not null || DoneOpen is not null || Zoom is not null;

    public static ProjectViewState? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o) return null;
            string Str(string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
            bool Flag(string k) => o[k] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
            Guid? Id(string k) => Guid.TryParse(Str(k), out var g) ? g : null;
            var state = new ProjectViewState
            {
                Tab = int.TryParse(Str("tab"), out var t) ? t : 0, Priority = Str("priority"), Status = Str("status"), Search = Str("search"),
                MyTasks = Flag("myTasks"), Overdue = Flag("overdue"), GroupId = Id("groupId"), AssigneeId = Id("assigneeId"),
                Zoom = Str("zoom") is { Length: > 0 } z ? z : null,
            };
            if (o["cols"] is JsonObject cols) state.Cols = ProjectTableColumns.Parse(cols.ToJsonString());
            if (o["collapsed"] is JsonObject folded)
            {
                List<Guid>? Ids(string k) => folded[k] is JsonArray a ? a.Select(x => Guid.TryParse(x?.GetValue<string>(), out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList() : null;
                state.TableCollapsed = Ids("table"); state.GanttCollapsed = Ids("gantt");
                state.DoneOpen = folded["done"] is JsonValue d && d.TryGetValue<bool>(out var open) ? open : null;
            }
            return state;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return null; }
    }

    /// The JSON to save. <paramref name="filters"/> / <paramref name="columns"/> / <paramref name="folded"/> choose which parts go in
    /// (the tab always does).
    public string ToJson(bool filters = true, bool columns = true, bool folded = true)
    {
        var o = new JsonObject { ["tab"] = Tab.ToString() };
        if (filters)
        {
            if (Priority.Length > 0) o["priority"] = Priority;
            if (Status.Length > 0) o["status"] = Status;
            if (Search.Length > 0) o["search"] = Search;
            if (MyTasks) o["myTasks"] = true;
            if (Overdue) o["overdue"] = true;
            if (GroupId is { } g) o["groupId"] = g.ToString();
            if (AssigneeId is { } a) o["assigneeId"] = a.ToString();
        }
        if (columns && Cols is not null) o["cols"] = JsonNode.Parse(ProjectTableColumns.Serialize(Cols));
        if (folded && (TableCollapsed is not null || GanttCollapsed is not null || DoneOpen is not null))
        {
            var c = new JsonObject();
            if (TableCollapsed is not null) c["table"] = new JsonArray(TableCollapsed.Select(x => (JsonNode)x.ToString()).ToArray());
            if (GanttCollapsed is not null) c["gantt"] = new JsonArray(GanttCollapsed.Select(x => (JsonNode)x.ToString()).ToArray());
            if (DoneOpen is { } open) c["done"] = open;
            o["collapsed"] = c;
        }
        if (folded && Zoom is not null && Tab == 7) o["zoom"] = Zoom;
        return o.ToJsonString();
    }

    /// Only the filters and the tab: two saved views are "the same view" when these match (columns and folded groups come with it).
    public string FilterKey() =>
        string.Join("|", new[] { $"tab={Tab}", $"priority={Priority}", $"status={Status}", $"search={Search}", $"mytasks={MyTasks}", $"overdue={Overdue}", $"groupid={GroupId}", $"assigneeid={AssigneeId}" }).ToLowerInvariant();
}

/// What the "Save what you see now" form asks for: the name and which parts to keep.
public sealed record ProjectViewSaveArgs(string Name, bool Filters, bool Columns, bool Folded, bool Shared, bool MakeDefault);

/// A saved view just applied (theme D2): the page hands this to the Table, Gantt and Board once, and each one re-reads what it
/// keeps (its own localStorage preference, already written by the page) or takes the value given here. Version tells "new" from "seen".
public sealed record ProjectViewUi(int Version, IReadOnlyList<Guid>? TableCollapsed, string? GanttZoom);
