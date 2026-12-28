using IPop.Application.Projects;
using Microsoft.AspNetCore.Components.Web;

namespace IPop.Web.Components.Projects;

// Projects v2 Table, part 3: selection for the bulk bar (shift-click ranges, select all, touch long-press).
public partial class ProjectTableView
{
    private Guid? selectionAnchor;
    private CancellationTokenSource? longPressCts;
    private bool suppressNextClick;

    /// Tasks in on-screen order (groups by SortOrder, open subtasks under their task), for shift-range and select-all.
    private List<Guid> VisibleOrder => renderOrder ??= ComputeVisibleOrder();

    private List<Guid> ComputeVisibleOrder()
    {
        BeginRenderIfNeeded();
        return Groups.OrderBy(g => g.SortOrder)
            .Where(g => !collapsedGroups.Contains(g.Id))
            .SelectMany(g => GroupRows(g.Id).Where(r => !r.IsAdd))
            .Select(r => r.Task.Id).ToList();
    }

    // Events can fire before the first render snapshot exists (tests, fast clicks).
    private void BeginRenderIfNeeded()
    {
        if (groupedRowsKey is null) BeginRender();
    }

    private Task SetSelection(IEnumerable<Guid> ids) => ReadOnly ? Task.CompletedTask : OnSelectionChanged.InvokeAsync(ids.ToHashSet());

    private Task ToggleSelect(Guid id, bool shift)
    {
        if (ReadOnly) return Task.CompletedTask;
        var next = SelectedIds.ToHashSet();
        var order = VisibleOrder;
        if (shift && selectionAnchor is { } anchor && order.IndexOf(anchor) is var a and >= 0 && order.IndexOf(id) is var b and >= 0)
        {
            var on = !next.Contains(id);
            foreach (var x in order.Skip(Math.Min(a, b)).Take(Math.Abs(a - b) + 1))
                if (on) next.Add(x); else next.Remove(x);
        }
        else if (!next.Remove(id)) next.Add(id);
        selectionAnchor = id;
        return OnSelectionChanged.InvokeAsync(next);
    }

    /// Esc clears the selection (the bar's close button says so) unless a menu is open: Esc closes that first.
    // Only wired while something is selected, so typing elsewhere in the Table does not round-trip every key.
    private Func<KeyboardEventArgs, Task>? RootKeyHandler => SelectedIds.Count > 0 && !ReadOnly ? RootKey : null;

    private Task RootKey(KeyboardEventArgs e) =>
        e.Key == "Escape" && !ReadOnly && SelectedIds.Count > 0 && OpenMenuKey is null && openGroupMenuId is null
            ? OnSelectionChanged.InvokeAsync(new HashSet<Guid>())
            : Task.CompletedTask;

    private async Task RowClick(ProjectTaskDto t)
    {
        if (suppressNextClick) { suppressNextClick = false; return; }
        await OnTaskClick.InvokeAsync(t);
    }

    // Touch: hold 450ms to select (a tap still opens the task).
    private async Task StartLongPress(Guid id, PointerEventArgs e)
    {
        if (ReadOnly) return;
        if (e.PointerType != "touch") return;
        CancelLongPress();
        var cts = longPressCts = new CancellationTokenSource();
        try { await Task.Delay(450, cts.Token); }
        catch (TaskCanceledException) { return; }
        if (cts.IsCancellationRequested) return;
        suppressNextClick = true;
        await ToggleSelect(id, false);
    }

    private void CancelLongPress()
    {
        longPressCts?.Cancel();
        longPressCts = null;
    }
}
