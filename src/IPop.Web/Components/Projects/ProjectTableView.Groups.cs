using IPop.Application.Projects;
using Microsoft.AspNetCore.Components.Web;

namespace IPop.Web.Components.Projects;

// Projects v2 Table, part 5: group header (rename, colour, move, delete), add group, quick add and drag to a group.
public partial class ProjectTableView
{
    private static readonly string[] GroupColors = ["#8E8E93", "#0A84FF", "#FF9F0A", "#34C759", "#7657C4", "#C0513A"];
    private static string ColorName(string hex) => hex switch { "#8E8E93" => "Gray", "#0A84FF" => "Blue", "#FF9F0A" => "Orange", "#34C759" => "Green", "#7657C4" => "Purple", "#C0513A" => "Brick red", _ => hex };
    private readonly HashSet<Guid> collapsedGroups = [];
    private bool addingGroup;
    private string newGroupName = "";
    private Guid? editingGroupId;
    private string editingGroupName = "";
    private Guid? dragTaskId;
    private Guid? openGroupMenuId;
    private readonly Dictionary<Guid, string> inlineTitles = [];
    private string subAddTitle = "";

    private void ToggleGroupMenu(Guid id) { var prev = openGroupMenuId; CloseAllPopovers(); if (prev != id) openGroupMenuId = id; }

    private async Task SaveNewGroup()
    {
        if (ReadOnly) return;
        var name = newGroupName.Trim();
        if (name.Length == 0) return;
        addingGroup = false;
        newGroupName = "";
        await OnCreateGroup.InvokeAsync(name);
    }

    private async Task OnGroupNameKey(KeyboardEventArgs args)
    {
        if (args.Key == "Enter") await SaveNewGroup();
        if (args.Key == "Escape") addingGroup = false;
    }

    private void StartRename(ProjectGroupDto group)
    {
        if (ReadOnly) return;
        editingGroupId = group.Id;
        editingGroupName = group.Name;
    }

    private async Task SaveRename(ProjectGroupDto group)
    {
        if (ReadOnly) return;
        var name = editingGroupName.Trim();
        editingGroupId = null;
        if (name.Length > 0 && name != group.Name)
            await OnUpdateGroup.InvokeAsync((group.Id, name, group.Color));
    }

    private async Task OnRenameKey(KeyboardEventArgs args, ProjectGroupDto group)
    {
        if (args.Key == "Enter") await SaveRename(group);
        if (args.Key == "Escape") editingGroupId = null;
    }

    private async Task DropInGroup(ProjectGroupDto group)
    {
        if (ReadOnly) return;
        if (dragTaskId is not { } taskId) return;
        dragTaskId = null;
        var task = Tasks.FirstOrDefault(t => t.Id == taskId);
        if (task is not null && task.GroupId != group.Id)
            await OnMoveToGroup.InvokeAsync((taskId, group.Id));
    }

    private string GetInlineTitle(Guid groupId) => inlineTitles.GetValueOrDefault(groupId) ?? "";

    private async Task SubmitInlineAdd(ProjectGroupDto group)
    {
        if (ReadOnly) return;
        var title = GetInlineTitle(group.Id).Trim();
        if (title.Length == 0) return;
        inlineTitles.Remove(group.Id);
        await OnQuickAddInGroup.InvokeAsync((group.Id, title));
    }

    private async Task OnInlineKey(KeyboardEventArgs e, ProjectGroupDto group)
    {
        if (e.Key == "Enter") await SubmitInlineAdd(group);
        else if (e.Key == "Escape") inlineTitles.Remove(group.Id);
    }

    /// The "+ Add subtask" line under an open task's subtasks.
    private async Task OnSubAddKey(KeyboardEventArgs e, Guid parentId)
    {
        if (ReadOnly) return;
        if (e.Key == "Escape") { subAddTitle = ""; return; }
        if (e.Key != "Enter" || string.IsNullOrWhiteSpace(subAddTitle)) return;
        var title = subAddTitle.Trim();
        subAddTitle = "";
        await OnQuickAddSubtask.InvokeAsync((parentId, title));
    }
}
