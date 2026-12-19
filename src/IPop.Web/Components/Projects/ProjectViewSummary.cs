using IPop.Application.Projects;

namespace IPop.Web.Components.Projects;

/// One line under a saved view's name (theme D2): what it is and what it keeps, e.g. "Table · Overdue · columns: Task, Owner, Due".
/// Names of people come from the project's member list (user id → name): never a NIK or a position.
public static class ProjectViewSummary
{
    /// The page's `tab` number → the view's key in <see cref="ProjectViewCatalog"/>.
    public static string KeyOfTab(int tab) => tab switch
    {
        0 => "board", 1 => "table", 2 => "timeline", 3 => "workload", 4 => "overview", 5 => "reports", 6 => "calendar", 7 => "gantt", _ => "table",
    };

    public static ProjectViewCatalog.View ViewOf(ProjectViewState state) => ProjectViewCatalog.Get(KeyOfTab(state.Tab));

    public sealed record Context(IReadOnlyList<ProjectGroupDto> Groups, IReadOnlyList<ProjectMemberDto> Members,
        IReadOnlyList<ProjectStatusOptionDto> Statuses, IReadOnlyList<ProjectFieldDto> Fields, Guid? CurrentUserId);

    /// The filters in words ("Person: me", "Status: Stuck", "Overdue", "High priority", "Group: Build", "Search: printer").
    public static List<string> Filters(ProjectViewState s, Context c)
    {
        var parts = new List<string>();
        if (s.MyTasks) parts.Add("Person: me");
        if (s.AssigneeId is { } a) parts.Add("Person: " + (a == c.CurrentUserId ? "me" : c.Members.FirstOrDefault(m => m.UserId == a)?.Name ?? "someone"));
        if (s.Status.Length > 0) parts.Add("Status: " + (c.Statuses.FirstOrDefault(o => o.Id.ToString() == s.Status)?.Label ?? Capitalise(s.Status)));
        if (s.Overdue) parts.Add("Overdue");
        if (s.Priority.Length > 0) parts.Add(Capitalise(s.Priority) + " priority");
        if (s.GroupId is { } g) parts.Add("Group: " + (c.Groups.FirstOrDefault(x => x.Id == g)?.Name ?? "a group"));
        if (s.Search.Length > 0) parts.Add($"Search: {s.Search}");
        return parts;
    }

    /// "columns: Task, Owner, Due, Vendor" — the visible columns in their saved order; null when the view keeps no columns.
    public static string? Columns(ProjectViewState s, Context c)
    {
        if (s.Cols is null) return null;
        var visible = ProjectTableColumns.Visible(c.Fields, s.Cols).Select(x => x.Label).ToList();
        return visible.Count == 0 ? null : "columns: " + string.Join(", ", visible);
    }

    public static string Summary(ProjectSavedViewDto view, Context c)
    {
        var s = ProjectViewState.Parse(view.StateJson);
        if (s is null) return "";
        var parts = new List<string> { ViewOf(s).Label };
        parts.AddRange(Filters(s, c));
        if (Columns(s, c) is { } cols) parts.Add(cols);
        var folded = (s.TableCollapsed?.Count ?? 0) + (s.GanttCollapsed?.Count ?? 0);
        if (folded > 0) parts.Add(folded == 1 ? "1 group folded" : $"{folded} groups folded");
        if (s.DoneOpen == true) parts.Add("Done open");
        if (s.Zoom is { } z && s.Tab == 7) parts.Add(z);
        if (!view.IsMine) parts.Add("by " + view.OwnerName);
        return string.Join(" · ", parts);
    }

    private static string Capitalise(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
