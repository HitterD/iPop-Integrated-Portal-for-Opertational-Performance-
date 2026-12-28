using IPop.Application.Projects;

namespace IPop.Web.Components.Projects;

// Projects v2 Table, part 4: the row popovers (status, owner, priority, due, subtasks, estimate, more, column menu).
// Only one is open at a time; it is portalled to <body> (ipop.menuSync) so the scrolling canvas can't clip it near
// the bottom of the list, and menuRef points at the open one.
public partial class ProjectTableView
{
    private string quickSubtaskTitle = "";
    private Guid? openStatusDropdownTaskId;
    private Guid? quickAssignTaskId;
    private Guid? openPriorityTaskId;
    private Guid? openDateTaskId;
    private Guid? openSubtaskTaskId;
    private Guid? openEstimateTaskId;
    private bool showColumnsMenu;

    private Microsoft.AspNetCore.Components.ElementReference menuRef;
    private string? portalKey;
    private Microsoft.JSInterop.DotNetObjectReference<ProjectTableView>? selfRef;

    private string? OpenMenuKey =>
        openStatusDropdownTaskId is { } a ? $"status:{a}"
        : openPriorityTaskId is { } b ? $"priority:{b}"
        : quickAssignTaskId is { } c ? $"assign:{c}"
        : openDateTaskId is { } d ? $"due:{d}"
        : openSubtaskTaskId is { } e ? $"sub:{e}"
        : openMoreTaskId is { } f ? $"more:{f}"
        : openEstimateTaskId is { } g ? $"est:{g}"
        : openColMenu is { } h ? $"col:{openColMenuGroup}:{h}"
        : showColumnsMenu ? "cols"
        : null;

    private bool OpenMenuAlignsRight => openMoreTaskId.HasValue || openEstimateTaskId.HasValue || showColumnsMenu;

    private void CloseAllPopovers()
    {
        openStatusDropdownTaskId = null;
        quickAssignTaskId = null;
        openPriorityTaskId = null;
        openDateTaskId = null;
        openSubtaskTaskId = null;
        openEstimateTaskId = null;
        openMoreTaskId = null;
        showColumnsMenu = false;
        openGroupMenuId = null;
        openColMenu = null;
        openColMenuGroup = null;
    }

    private void ToggleStatusDropdown(Guid taskId)
    {
        if (ReadOnly) return;
        var prev = openStatusDropdownTaskId;
        CloseAllPopovers();
        if (prev != taskId) openStatusDropdownTaskId = taskId;
    }

    private void ToggleQuickAssign(Guid taskId)
    {
        if (ReadOnly) return;
        var prev = quickAssignTaskId;
        CloseAllPopovers();
        if (prev != taskId) quickAssignTaskId = taskId;
    }

    private void TogglePriorityDropdown(Guid taskId)
    {
        if (ReadOnly) return;
        var prev = openPriorityTaskId;
        CloseAllPopovers();
        if (prev != taskId) openPriorityTaskId = taskId;
    }

    private void ToggleDateDropdown(Guid taskId)
    {
        if (ReadOnly) return;
        var prev = openDateTaskId;
        CloseAllPopovers();
        if (prev != taskId) openDateTaskId = taskId;
    }

    private void ToggleSubtaskDropdown(Guid taskId)
    {
        if (ReadOnly) return;
        var prev = openSubtaskTaskId;
        CloseAllPopovers();
        quickSubtaskTitle = "";
        if (prev != taskId) openSubtaskTaskId = taskId;
    }

    private void ToggleEstimateDropdown(Guid taskId)
    {
        if (ReadOnly) return;
        var prev = openEstimateTaskId;
        CloseAllPopovers();
        if (prev != taskId) openEstimateTaskId = taskId;
    }

    private async Task SetPriority(ProjectTaskDto task, string? priority)
    {
        if (ReadOnly) return;
        CloseAllPopovers();
        await OnPriorityChangeDirect.InvokeAsync((task, priority));
    }

    private async Task SetDueDate(ProjectTaskDto task, DateTime? dueDate)
    {
        if (ReadOnly) return;
        CloseAllPopovers();
        await OnDueDateChangeDirect.InvokeAsync((task, dueDate));
    }

    private async Task SetEstimate(ProjectTaskDto task, decimal? estimate)
    {
        if (ReadOnly) return;
        CloseAllPopovers();
        await OnEstimateChangeDirect.InvokeAsync((task, estimate));
    }

    private async Task SubmitQuickSubtask(Guid taskId)
    {
        if (ReadOnly) return;
        if (string.IsNullOrWhiteSpace(quickSubtaskTitle)) return;
        var title = quickSubtaskTitle.Trim();
        quickSubtaskTitle = "";
        CloseAllPopovers();
        await OnQuickAddSubtask.InvokeAsync((taskId, title));
    }

    /// The 1/3 badge: opens the subtasks under their task when there are any, else the add-a-subtask popover.
    private void BadgeClick(ProjectTaskDto t)
    {
        if (t.SubtaskCount > 0 && Tasks.Any(s => s.ParentTaskId == t.Id)) { CloseAllPopovers(); ToggleExpanded(t.Id); }
        else ToggleSubtaskDropdown(t.Id);
    }
}
