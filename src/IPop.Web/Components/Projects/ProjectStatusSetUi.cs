using IPop.Application.Projects;

namespace IPop.Web.Components.Projects;

/// Wording and matching for status sets (theme A2): the New project picker and the Statuses modal bar.
public static class ProjectStatusSetUi
{
    /// The line next to a set's name: "Today's default" for Standard, who saved a team set otherwise. Null for the other built-ins.
    public static string? Tag(ProjectStatusSetDto s)
    {
        if (s.Id == ProjectStatusSetCatalog.StandardId) return "Today's default";
        if (s.IsBuiltIn) return null;
        if (s.Mine) return "Saved by you";
        var by = !string.IsNullOrWhiteSpace(s.DepartmentName) ? s.DepartmentName : s.CreatedByName;
        return string.IsNullOrWhiteSpace(by) ? "Team set" : "Saved by " + by;
    }

    /// True when the project's statuses are exactly the set's (name, colour, group and order), so the bar can name it.
    public static bool Matches(IReadOnlyList<ProjectStatusOptionDto> current, ProjectStatusSetDto set) =>
        current.Count == set.Statuses.Count
        && current.OrderBy(o => o.SortOrder).Zip(set.Statuses).All(p =>
            string.Equals(p.First.Label.Trim(), p.Second.Label, StringComparison.OrdinalIgnoreCase)
            && string.Equals(p.First.Color, p.Second.Color, StringComparison.OrdinalIgnoreCase) && p.First.Stage == p.Second.Stage);

    /// Server error codes of the status-set endpoints as a sentence; status codes fall through to the Statuses wording.
    public static string FriendlyError(string body) =>
        body.Contains("duplicate_name") ? "You already have a set with that name. Pick another name."
        : body.Contains("invalid_name") ? $"Give the set a name of 1 to {ProjectStatusSetCatalog.MaxNameLength} characters."
        : body.Contains("too_many_sets") ? $"You can keep up to {ProjectStatusSetCatalog.MaxPerOwner} sets. Delete one you no longer use first."
        : body.Contains("built_in") ? "Built-in sets can't be changed."
        : body.Contains("status_set_not_found") || body.Contains("not_found") ? "That set is not available any more. Close this window and reopen it."
        : ProjectStatusCategory.FriendlyError(body);
}
