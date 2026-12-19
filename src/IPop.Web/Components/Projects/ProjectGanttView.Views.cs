using Microsoft.AspNetCore.Components;

namespace IPop.Web.Components.Projects;

// Gantt, saved views (theme D2): a view brings which groups are folded (the page writes them into the Gantt's own
// localStorage preference first) and the zoom.
public partial class ProjectGanttView
{
    /// A saved view that was just applied; null the rest of the time.
    [Parameter] public ProjectViewUi? ViewUi { get; set; }
    private int appliedViewUi;

    private async Task ApplyViewUiAsync()
    {
        if (ViewUi is not { } ui || ui.Version == appliedViewUi) return;
        appliedViewUi = ui.Version;
        if (ui.GanttZoom is { } z && Enum.TryParse<GanttZoom>(z, true, out var zz)) zoom = zz;
        if (dto is null) return;   // still loading: LoadAsync reads the folded groups itself
        collapsedLoaded = false;
        await LoadCollapsedAsync();
        collapsedLoaded = true;
        Relayout();
        await SavePrefs();
    }
}
