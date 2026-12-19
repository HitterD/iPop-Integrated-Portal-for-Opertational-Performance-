using Microsoft.AspNetCore.Components;

namespace IPop.Web.Components.Projects;

// Projects v2 Table, saved views (theme D2): a view brings its columns (the page writes them into the same preference
// the Table keeps) and which groups are folded. The page also asks which groups are folded when it saves a view.
public partial class ProjectTableView
{
    /// A saved view that was just applied; null the rest of the time.
    [Parameter] public ProjectViewUi? ViewUi { get; set; }
    private int appliedViewUi;

    /// The groups that are folded right now (for "Save view" with Collapsed groups ticked).
    public IReadOnlyList<Guid> CollapsedGroupIds => collapsedGroups.ToList();

    private void ApplyViewUi()
    {
        if (ViewUi is not { } ui || ui.Version == appliedViewUi) return;
        appliedViewUi = ui.Version;
        loadedPrefKey = null;   // read the columns again
        if (ui.TableCollapsed is null) return;
        var known = Groups.Select(g => g.Id).ToHashSet();
        collapsedGroups.Clear();
        foreach (var id in ui.TableCollapsed.Where(known.Contains)) collapsedGroups.Add(id);
    }
}
