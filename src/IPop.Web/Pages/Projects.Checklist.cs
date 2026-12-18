// Projects page: checklist items (subtasks) of the open task: rename and reorder.
// Add, tick and delete live in Projects.razor next to the task handlers they share.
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
        if (!res.IsSuccessStatusCode) Toasts.Show("Couldn't rename the checklist item.", ToastKind.Error);
        await LoadSubtasks(editingTask.Id);
        await InvokeAsync(StateHasChanged);
    }

    private async Task HandleReorderSubtasks(IReadOnlyList<Guid> ids)
    {
        if (!CanWriteTasks || editingTask is null) return;
        using var res = await Auth.SendAsync(HttpMethod.Put, $"/api/projects/tasks/{editingTask.Id}/subtasks/order", new ReorderSubtasksRequest(ids));
        if (!res.IsSuccessStatusCode) Toasts.Show("Couldn't reorder the checklist. It was reloaded.", ToastKind.Error);
        await LoadSubtasks(editingTask.Id);
        await InvokeAsync(StateHasChanged);
    }
}
