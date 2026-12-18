// Projects page: the subtasks of the open task: rename and reorder, and the refresh after "Make subtask".
// Add, tick and delete live in Projects.razor next to the task handlers they share. The light Checklist
// (ProjectLightChecklist) talks to its own API and only calls back here when it made a subtask.
using IPop.Application.Projects;
using IPop.Web.Services;

namespace IPop.Web.Pages;

public partial class Projects
{
    private async Task HandleRenameSubtask((Guid Id, string Title) arg)
    {
        if (!CanWriteTasks || editingTask is null) return;
        var req = new UpdateTaskRequest(arg.Title, null, null, null, null, null, null, null, null, null, null, null, null, null);
        using var res = await Auth.SendAsync(HttpMethod.Put, $"/api/projects/tasks/{arg.Id}", req);
        if (!res.IsSuccessStatusCode) Toasts.Show("Couldn't rename the subtask.", ToastKind.Error);
        await LoadSubtasks(editingTask.Id);
        await InvokeAsync(StateHasChanged);
    }

    private async Task HandleReorderSubtasks(IReadOnlyList<Guid> ids)
    {
        if (!CanWriteTasks || editingTask is null) return;
        using var res = await Auth.SendAsync(HttpMethod.Put, $"/api/projects/tasks/{editingTask.Id}/subtasks/order", new ReorderSubtasksRequest(ids));
        if (!res.IsSuccessStatusCode) Toasts.Show("Couldn't reorder the subtasks. It was reloaded.", ToastKind.Error);
        await LoadSubtasks(editingTask.Id);
        await InvokeAsync(StateHasChanged);
    }

    /// "Make subtask" in the light Checklist created a subtask under the open task: show it in Subtasks and on the
    /// board/list (the new row also changes the task's subtask count and progress).
    private async Task HandleSubtaskMade()
    {
        if (editingTask is null) return;
        await LoadSubtasks(editingTask.Id);
        await LoadKanban();
        await LoadTaskList();
        await InvokeAsync(StateHasChanged);
    }
}
