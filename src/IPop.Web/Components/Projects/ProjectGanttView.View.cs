using System.Text.Json;
using IPop.Application.Projects;
using Microsoft.JSInterop;

namespace IPop.Web.Components.Projects;

/// The Gantt's "View" menu (layer switches, Unscheduled rows, Collapse all / Expand all), which groups are folded
/// (remembered per user and project) and the MS Project import hand-over.
public partial class ProjectGanttView
{
    private bool collapsedLoaded;

    private string HolidayList => string.Join(',', holidaySet.OrderBy(d => d).Select(d => d.ToString("yyyy-MM-dd")));
    private string CollapsedKey => $"ipop.gantt.collapsed.{CurrentUserId?.ToString() ?? "anon"}.{ProjectId}";

    private async Task FlipLayer(string key)
    {
        switch (key)
        {
            case "crit": showCrit = !showCrit; break;
            case "base": showBase = !showBase; break;
            case "slack": showSlack = !showSlack; break;
            case "wbs": showWbs = !showWbs; break;
            case "unsched": showUnsched = !showUnsched; Relayout(); break;
        }
        await SavePrefs();
    }

    /// Every group (milestones included) folds into its summary bar. The Unscheduled section has its own switch.
    private Task CollapseAll()
    {
        if (layout is null) return Task.CompletedTask;
        popup = null;
        foreach (var l in layout.Lines.Where(l => l.Kind == GanttLineKind.Group && l.Id != GanttLayout.UnscheduledGroupId)) collapsed.Add(l.Id);
        Relayout();
        return SaveCollapsedAsync();
    }

    private Task ExpandAll()
    {
        popup = null;
        collapsed.Clear();
        Relayout();
        return SaveCollapsedAsync();
    }

    private async Task LoadCollapsedAsync()
    {
        collapsedLoaded = true;
        try
        {
            var raw = await JS.InvokeAsync<string?>("localStorage.getItem", CollapsedKey);
            if (string.IsNullOrWhiteSpace(raw)) return;
            var ids = JsonSerializer.Deserialize<List<Guid>>(raw) ?? [];
            var known = (dto?.Groups.Select(g => g.Id) ?? []).Append(GanttLayout.MilestonesGroupId).Append(GanttLayout.UnscheduledGroupId).ToHashSet();
            collapsed.Clear();
            foreach (var id in ids.Where(known.Contains)) collapsed.Add(id);
        }
        catch { /* storage blocked or bad JSON: everything open */ }
    }

    private async Task SaveCollapsedAsync()
    {
        try { await JS.InvokeVoidAsync("localStorage.setItem", CollapsedKey, JsonSerializer.Serialize(collapsed.ToList())); }
        catch { }
    }

    private async Task OnImportedAsync(MsProjectImportResultDto r)
    {
        renderKey++;
        await LoadAsync(true);
        ShowToast($"Imported <b>{r.TaskCount}</b> tasks in {r.GroupCount} phases.", false, false, [], 4000);
    }
}
