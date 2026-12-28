// Projects page: saved views (Fase 2c, theme D2). Moved out of Projects.razor.
// A view keeps the tab and filters, and optionally the Table columns and the folded groups (Table, Gantt, Board Done).
// Mine and the ones shared with the project; one can be the user's default (opens by itself when the project opens).
using System.Net.Http.Json;
using System.Text.Json;
using IPop.Application.Projects;
using IPop.Web.Components.Projects;
using IPop.Web.Services;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Projects
{
    private List<ProjectSavedViewDto> savedViews = [];
    private Guid? appliedViewId;
    private ProjectViewUi? viewUi;
    private int viewUiVersion;

    private async Task LoadSavedViews()
    {
        if (selectedProjectId == Guid.Empty) { savedViews = []; return; }
        var projectId = selectedProjectId;
        var list = await Auth.GetAsync<List<ProjectSavedViewDto>>($"/api/projects/{projectId}/views");
        if (projectId == selectedProjectId) savedViews = list ?? [];
    }

    private string ColsPrefKey => $"projects.cols.{currentUserId}.{selectedProjectId}";
    private string GanttCollapsedKey => $"ipop.gantt.collapsed.{currentUserId?.ToString() ?? "anon"}.{selectedProjectId}";
    private string DonePrefKeyOfPage => $"projects.doneOpen.{currentUserId}.{selectedProjectId}";
    private string ViewSurface => ProjectViewSummary.KeyOfTab(tab);

    /// The filters and the tab as they are now (what the page can read without asking the browser).
    private ProjectViewState CurrentViewState() => new()
    {
        Tab = tab, Priority = priorityFilter ?? "", Search = taskSearchQuery?.Trim() ?? "", MyTasks = myTasksOnly, Overdue = overdueOnly,
        Status = tab == 1 ? listStatusFilter ?? "" : "", GroupId = selectedGroupId, AssigneeId = tab == 1 ? listAssigneeId : null,
    };

    private ProjectViewSummary.Context ViewContext => new(projectGroups, projectMembers, statusOptions, projectFields, currentUserId);
    private IReadOnlyList<string> ViewFilterHints => ProjectViewSummary.Filters(CurrentViewState(), ViewContext);
    private bool FiltersDifferFromDefault => CurrentViewState().HasFilters;

    /// The view the page is showing: the one just applied while its filters still hold, else the first saved view with the same non-empty filters.
    private Guid? ActiveSavedViewId
    {
        get
        {
            var now = CurrentViewState();
            var key = now.FilterKey();
            if (appliedViewId is { } id && savedViews.FirstOrDefault(v => v.Id == id) is { } applied
                && ProjectViewState.Parse(applied.StateJson) is { } a && a.FilterKey() == key) return id;
            if (!now.HasFilters) return null;
            return savedViews.FirstOrDefault(v => ProjectViewState.Parse(v.StateJson) is { HasFilters: true } st && st.FilterKey() == key)?.Id;
        }
    }

    /// The state to save: the filters, plus the parts asked for that this view of the project has.
    private async Task<ProjectViewState> CaptureViewStateAsync(bool columns, bool folded)
    {
        var state = CurrentViewState();
        try
        {
            if (columns && ViewSurface == "table")
                state.Cols = ProjectTableColumns.Parse(await JS.InvokeAsync<string?>("ipop.prefGet", ColsPrefKey));
            if (folded)
                switch (ViewSurface)
                {
                    case "table": state.TableCollapsed = tableView?.CollapsedGroupIds.ToList(); break;
                    case "board": state.DoneOpen = await JS.InvokeAsync<string?>("ipop.prefGet", DonePrefKeyOfPage) == "1"; break;
                    case "gantt":
                        var raw = await JS.InvokeAsync<string?>("localStorage.getItem", GanttCollapsedKey);
                        state.GanttCollapsed = string.IsNullOrWhiteSpace(raw) ? [] : JsonSerializer.Deserialize<List<Guid>>(raw) ?? [];
                        var prefs = await JS.InvokeAsync<string?>("localStorage.getItem", ProjectGanttView.PrefsKey);
                        if (!string.IsNullOrWhiteSpace(prefs) && JsonDocument.Parse(prefs).RootElement.TryGetProperty("zoom", out var z) && z.GetString() is { } zoomName) state.Zoom = zoomName;
                        break;
                }
        }
        catch { /* storage blocked: keep the filters only */ }
        return state;
    }

    private async Task ApplySavedView(ProjectSavedViewDto view)
    {
        if (ProjectViewState.Parse(view.StateJson) is not { } st) return;
        priorityFilter = st.Priority;
        taskSearchQuery = st.Search;
        myTasksOnly = st.MyTasks;
        overdueOnly = st.Overdue;
        listStatusFilter = st.Status;
        selectedGroupId = st.GroupId is { } gid && projectGroups.Any(g => g.Id == gid) ? gid : null;
        listUnassignedOnly = false;
        listAssigneeId = st.AssigneeId is { } aid && projectMembers.Any(m => m.UserId == aid) ? aid : null;
        selectedTaskIds = new HashSet<Guid>();
        if (st.Tab is >= 0 and <= 7) { tab = st.Tab; viewKey = null; EnsureValidView(); }
        appliedViewId = view.Id;
        await WriteViewPartsAsync(st);
        await LoadKanban();
        await LoadTaskList();
        await LoadTimeline();
        if (tab == 3) await LoadWorkloadData();
        await ReloadCalendar();
        StateHasChanged();
        await JS.InvokeVoidAsync("ipop.icons");
        await Task.Delay(60);
        viewUi = null;   // the Table, Gantt and Board have taken it
        StateHasChanged();
    }

    /// Columns and folded groups go into the same preferences the Table, Gantt and Board keep, so they behave as if the user had set them.
    private async Task WriteViewPartsAsync(ProjectViewState st)
    {
        try
        {
            if (st.Cols is not null) await JS.InvokeVoidAsync("ipop.prefSet", ColsPrefKey, ProjectTableColumns.Serialize(st.Cols));
            if (st.GanttCollapsed is not null) await JS.InvokeVoidAsync("localStorage.setItem", GanttCollapsedKey, JsonSerializer.Serialize(st.GanttCollapsed));
            if (st.DoneOpen is { } open) await JS.InvokeVoidAsync("ipop.prefSet", DonePrefKeyOfPage, open ? "1" : "0");
        }
        catch { /* storage blocked: the filters still apply */ }
        viewUi = new ProjectViewUi(++viewUiVersion, st.TableCollapsed, st.Zoom);
        StateHasChanged();
    }

    /// Opening a project shows the user's default view, unless a link points at one task. Not on phones (their view list is unchanged).
    private async Task ApplyDefaultViewOnOpenAsync()
    {
        if (Phone.IsPhone || highlightTaskId is not null) return;
        if (savedViews.FirstOrDefault(v => v.IsDefault) is { } view) await ApplySavedView(view);
    }

    private static string SavedViewError(string? code) => code switch
    {
        "invalid_name" => "View name is required (max. 40 characters).",
        "too_many_views" => "You can have at most 20 views in a project.",
        "forbidden" => "Viewers can use views but not save or change them. Only the project owner and managers share them.",
        "view_not_found" => "This view no longer exists.",
        "state_too_large" => "This view holds too much to save. Leave out the columns or folded groups.",
        _ => "Couldn't save the view.",
    };

    /// The API answers 200 with the view itself, or 4xx with { code }.
    private async Task<ProjectSavedViewDto?> SendSavedView(HttpMethod method, string url, SaveProjectViewRequest req)
    {
        var res = await Auth.SendAsync(method, url, req);
        if (!res.IsSuccessStatusCode)
        {
            string? code = null;
            try { code = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString(); } catch { }
            Toasts.Show(SavedViewError(code), ToastKind.Error);
            return null;
        }
        ProjectSavedViewDto? view = null;
        try { view = await res.Content.ReadFromJsonAsync<ProjectSavedViewDto>(); } catch { }
        await LoadSavedViews();
        StateHasChanged();
        await JS.InvokeVoidAsync("ipop.icons");
        return view ?? savedViews.FirstOrDefault(v => v.Name == req.Name);
    }

    /// The phone's filter sheet: filters only, as before.
    private Task SaveCurrentView(string name) => SaveViewAsync(new ProjectViewSaveArgs(name, true, false, false, false, false));

    private async Task SaveViewAsync(ProjectViewSaveArgs a)
    {
        if (selectedProjectId == Guid.Empty) return;
        var state = await CaptureViewStateAsync(a.Columns, a.Folded);
        var json = state.ToJson(a.Filters, a.Columns, a.Folded);
        if (await SendSavedView(HttpMethod.Post, $"/api/projects/{selectedProjectId}/views", new SaveProjectViewRequest(a.Name, json, a.Shared, a.MakeDefault ? true : null)) is { } saved)
        {
            appliedViewId = saved.Id;
            Toasts.Show($"View \"{a.Name}\" saved.", ToastKind.Success);
        }
    }

    private Task RenameSavedView((ProjectSavedViewDto View, string Name) arg) =>
        SendSavedView(HttpMethod.Put, $"/api/projects/views/{arg.View.Id}", new SaveProjectViewRequest(arg.Name, arg.View.StateJson, arg.View.IsShared));

    private async Task ToggleShareSavedView(ProjectSavedViewDto view)
    {
        if (await SendSavedView(HttpMethod.Put, $"/api/projects/views/{view.Id}", new SaveProjectViewRequest(view.Name, view.StateJson, !view.IsShared)) is not null)
            Toasts.Show(view.IsShared ? "View is now private." : "View shared with project members.", ToastKind.Success);
    }

    private async Task SetDefaultView((ProjectSavedViewDto View, bool On) arg)
    {
        var res = await Auth.SendAsync(HttpMethod.Put, $"/api/projects/{selectedProjectId}/views/default", new SetDefaultViewRequest(arg.On ? arg.View.Id : null));
        if (!res.IsSuccessStatusCode) { Toasts.Show("Couldn't change the default view.", ToastKind.Error); return; }
        await LoadSavedViews();
        StateHasChanged();
        await JS.InvokeVoidAsync("ipop.icons");
        Toasts.Show(arg.On ? $"\"{arg.View.Name}\" now opens by default." : "No default view now.", ToastKind.Success);
    }

    private async Task DeleteSavedView(ProjectSavedViewDto view)
    {
        var res = await Auth.SendAsync(HttpMethod.Delete, $"/api/projects/views/{view.Id}", null);
        if (!res.IsSuccessStatusCode) { Toasts.Show("Couldn't delete the view.", ToastKind.Error); return; }
        if (appliedViewId == view.Id) appliedViewId = null;
        await LoadSavedViews();
        StateHasChanged();
        var projectId = view.ProjectId;
        // Undo re-creates it (new id); only the owner's views can be restored this way.
        if (view.IsMine)
            Toasts.ShowUndo($"View \"{view.Name}\" deleted.", async () =>
            {
                await SendSavedView(HttpMethod.Post, $"/api/projects/{projectId}/views", new SaveProjectViewRequest(view.Name, view.StateJson, view.IsShared, view.IsDefault ? true : null));
            }, "Undo", 8000);
        else
            Toasts.Show($"View \"{view.Name}\" deleted.", ToastKind.Success);
    }
}
