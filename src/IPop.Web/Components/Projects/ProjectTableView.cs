using IPop.Application.Projects;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace IPop.Web.Components.Projects;

/// One line of a group: a task, a subtask under an expanded task, or the "+ Add subtask" line under the last one.
public sealed record TableRow(ProjectTaskDto Task, bool IsSub = false, bool IsAdd = false);

// Projects v2 Table, part 1: parameters, the filtered/grouped row snapshot and the render lifecycle.
// Columns live in ProjectTableView.Columns.cs, selection in .Selection.cs, popovers in .Popovers.cs, groups in .Groups.cs.
public partial class ProjectTableView
{
    [Parameter] public bool ReadOnly { get; set; }
    [Parameter] public IReadOnlyList<ProjectTaskDto> Tasks { get; set; } = [];
    [Parameter] public List<ProjectMemberDto> Members { get; set; } = [];
    [Parameter] public List<ProjectGroupDto> Groups { get; set; } = [];
    [Parameter] public List<ProjectFieldDto> Fields { get; set; } = [];
    [Parameter] public Dictionary<Guid, Dictionary<Guid, string>> FieldValues { get; set; } = [];
    [Parameter] public EventCallback<(Guid TaskId, Guid FieldId, string? Value)> OnSetFieldValue { get; set; }
    [Parameter] public EventCallback<Guid> OnDeleteField { get; set; }
    [Parameter] public bool CanManageGroups { get; set; }
    [Parameter] public EventCallback<string> OnCreateGroup { get; set; }
    [Parameter] public EventCallback<(Guid Id, string Name, string Color)> OnUpdateGroup { get; set; }
    [Parameter] public EventCallback<Guid> OnDeleteGroup { get; set; }
    [Parameter] public EventCallback<(Guid Id, int Offset)> OnReorderGroup { get; set; }
    [Parameter] public EventCallback<(Guid TaskId, Guid GroupId)> OnMoveToGroup { get; set; }
    [Parameter] public string SearchQuery { get; set; } = "";
    [Parameter] public bool MyTasksOnly { get; set; }
    [Parameter] public bool OverdueOnly { get; set; }
    [Parameter] public string PriorityFilter { get; set; } = "";
    [Parameter] public Guid? CurrentUserId { get; set; }
    [Parameter] public string StatusFilter { get; set; } = "";

    [Parameter] public EventCallback<ProjectTaskDto> OnTaskClick { get; set; }
    [Parameter] public EventCallback<string> OnFilterChanged { get; set; }
    [Parameter] public EventCallback<(ProjectTaskDto Task, string NewStatus, Guid? StatusOptionId)> OnStatusChangeDirect { get; set; }
    /// The project's custom statuses (label, colour, stage); empty falls back to the four stages.
    [Parameter] public List<ProjectStatusOptionDto> StatusOptions { get; set; } = [];
    [Parameter] public bool CanEditStatuses { get; set; }
    [Parameter] public EventCallback OnEditStatuses { get; set; }
    /// "+" column button: the page opens its add-field flow.
    [Parameter] public EventCallback OnAddField { get; set; }
    [Parameter] public EventCallback<(ProjectTaskDto Task, string? Priority)> OnPriorityChangeDirect { get; set; }
    [Parameter] public EventCallback<(ProjectTaskDto Task, DateTime? DueDate)> OnDueDateChangeDirect { get; set; }
    [Parameter] public EventCallback<(ProjectTaskDto Task, decimal? EstimatedHours)> OnEstimateChangeDirect { get; set; }
    [Parameter] public EventCallback<(Guid TaskId, string Title)> OnQuickAddSubtask { get; set; }
    [Parameter] public EventCallback<(string Status, string Title)> OnQuickAdd { get; set; }
    [Parameter] public EventCallback<(Guid GroupId, string Title)> OnQuickAddInGroup { get; set; }
    [Parameter] public EventCallback<(Guid TaskId, Guid UserId, bool IsAssigned)> OnToggleAssignee { get; set; }
    [Parameter] public EventCallback<ProjectTaskDto> OnRequestExtension { get; set; }

    /// localStorage key of the column preference (order, hidden, widths): per user and per project.
    [Parameter] public string? PrefKey { get; set; }
    /// The key older builds wrote (the caller's NIK in place of the user id): read once when PrefKey has nothing yet,
    /// then copied to PrefKey. Never written after that.
    [Parameter] public string? LegacyPrefKey { get; set; }

    // Selection for bulk actions (owned by the page, which renders the bulk bar).
    [Parameter] public IReadOnlySet<Guid> SelectedIds { get; set; } = new HashSet<Guid>();
    [Parameter] public EventCallback<IReadOnlySet<Guid>> OnSelectionChanged { get; set; }

    private Task Mutate(Func<Task> action) => ReadOnly ? Task.CompletedTask : action();

    // Per-render snapshot: with 300 rows the column template, visible columns, filtered list and select-all order
    // were rebuilt for every row and group header (thousands of LINQ/string allocations per render).
    private Dictionary<Guid, List<ProjectTaskDto>> groupedTop = [];
    private Dictionary<Guid, List<TableRow>> groupedRows = [];
    private object? groupedRowsKey;
    private List<ProjectTaskDto> GroupItems(Guid groupId) => groupedTop.GetValueOrDefault(groupId) ?? [];
    private List<TableRow> GroupRows(Guid groupId) => groupedRows.GetValueOrDefault(groupId) ?? [];
    private List<ProjectTaskDto>? renderFiltered;
    private List<Guid>? renderOrder;

    private void BeginRender()
    {
        renderCols = null; renderTemplate = null; renderFiltered = null; renderOrder = null;
        renderCols = ProjectTableColumns.Visible(Fields, prefs);
        renderTemplate = ProjectTableColumns.Template(renderCols, prefs);
        var key = (Tasks, SearchQuery, MyTasksOnly, OverdueOnly, PriorityFilter, CurrentUserId, StatusFilter, expandVersion, ReadOnly);
        if (Equals(groupedRowsKey, key)) return;
        renderFiltered = ComputeFiltered();
        var children = renderFiltered.Where(t => t.ParentTaskId is not null).GroupBy(t => t.ParentTaskId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderBy(t => t.SortOrder).ThenBy(t => t.Title).ToList());
        groupedTop = renderFiltered.Where(t => t.ParentTaskId is null).GroupBy(t => t.GroupId).ToDictionary(g => g.Key, g => g.ToList());
        groupedRows = groupedTop.ToDictionary(g => g.Key, g => g.Value.SelectMany(t => RowsOf(t, children)).ToList());
        groupedRowsKey = key;
    }

    /// A task, then (when its badge is open) its subtasks and an add line for new ones.
    private IEnumerable<TableRow> RowsOf(ProjectTaskDto t, Dictionary<Guid, List<ProjectTaskDto>> children)
    {
        yield return new TableRow(t);
        if (!expanded.Contains(t.Id)) yield break;
        foreach (var s in children.GetValueOrDefault(t.Id) ?? []) yield return new TableRow(s, IsSub: true);
        if (!ReadOnly) yield return new TableRow(t, IsAdd: true);
    }

    private List<ProjectTaskDto> FilteredTasks => renderFiltered ?? ComputeFiltered();

    private List<ProjectTaskDto> ComputeFiltered()
    {
        var list = Tasks.AsEnumerable();
        if (!string.IsNullOrEmpty(StatusFilter))
            list = list.Where(t => t.Status == StatusFilter || (Guid.TryParse(StatusFilter, out var sid) && t.StatusOptionId == sid));
        if (MyTasksOnly)
            list = list.Where(t => ProjectUiHelpers.IsAssignedToUser(t, CurrentUserId));
        if (OverdueOnly)
            list = list.Where(t => t.DueDate.HasValue && t.DueDate.Value.Date < DateTime.Today && t.Status != "done");
        if (!string.IsNullOrWhiteSpace(PriorityFilter))
            list = list.Where(t => string.Equals(t.Priority, PriorityFilter, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(SearchQuery))
            list = list.Where(t => t.Title.Contains(SearchQuery, StringComparison.OrdinalIgnoreCase)
                || (t.Tags?.Contains(SearchQuery, StringComparison.OrdinalIgnoreCase) ?? false));
        return list.ToList();
    }

    // Subtasks open under their task (the 1/3 badge or the arrow). Local to this screen, not saved.
    private readonly HashSet<Guid> expanded = [];
    private int expandVersion;

    private void ToggleExpanded(Guid taskId)
    {
        if (!expanded.Remove(taskId)) expanded.Add(taskId);
        expandVersion++;
    }

    protected override async Task OnParametersSetAsync()
    {
        if (ReadOnly) { CloseAllPopovers(); CancelLongPress(); suppressNextClick = false; dragTaskId = null; addingGroup = false; editingGroupId = null; }
        TrackFreshRows();
        ApplyViewUi();
        await LoadPrefsAsync();
    }

    /// Rows that appeared since the last render rise in (not on first load or when switching project).
    private void TrackFreshRows()
    {
        var ids = Tasks.Select(t => t.Id).ToHashSet();
        var pid = Tasks.Count > 0 ? Tasks[0].ProjectId : (Guid?)null;
        freshIds = knownIds is not null && pid == knownProjectId ? ids.Where(id => !knownIds.Contains(id)).ToHashSet() : [];
        knownIds = ids;
        knownProjectId = pid;
    }

    private HashSet<Guid> freshIds = [];
    private HashSet<Guid>? knownIds;
    private Guid? knownProjectId;

    // Phase 3: ▶/⏸ per row. Viewers and outsiders cannot log time (the server enforces it too).
    private bool CanTrackTime => !ReadOnly && Members.Any(m => m.UserId == CurrentUserId && m.Role != "viewer");
    private Guid? timerBusy;
    private bool timerHooked;

    protected override void OnInitialized()
    {
        Timer.Changed += OnTimerChanged;
        timerHooked = true;
    }

    private void OnTimerChanged() => _ = InvokeAsync(StateHasChanged);

    private async Task ToggleTimer(Guid taskId)
    {
        if (ReadOnly) return;
        timerBusy = taskId;
        try
        {
            var err = Timer.IsRunning(taskId) ? await Timer.StopTimerAsync() : await Timer.StartTimerAsync(taskId);
            if (err is not null) Toasts.Show(err == "forbidden" ? "You can't log time in this project." : "Couldn't update the timer.", IPop.Web.Services.ToastKind.Error);
        }
        finally { timerBusy = null; }
    }

    // Popovers render inside this component, so the parent's icon pass never sees them.
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // The per-render snapshot is only valid while rendering; events read live values.
        renderCols = null; renderTemplate = null; renderFiltered = null; renderOrder = null;
        await JS.InvokeVoidAsync("ipop.icons");
        if (!colsReady)
        {
            selfRef ??= DotNetObjectReference.Create(this);
            try { await JS.InvokeVoidAsync("ipopCols.init", rootRef, selfRef); colsReady = true; } catch { /* disposed circuit / prerender */ }
        }
        var key = OpenMenuKey;
        try
        {
            if (key is null)
            {
                if (portalKey is not null) await JS.InvokeVoidAsync("ipop.menuClose");
            }
            else
            {
                selfRef ??= DotNetObjectReference.Create(this);
                await JS.InvokeVoidAsync("ipop.menuSync", menuRef, selfRef, OpenMenuAlignsRight ? "right" : "left");
            }
        }
        catch { /* disposed circuit */ }
        portalKey = key;
    }

    [JSInvokable]
    public Task CloseMenuFromJs()
    {
        if (OpenMenuKey is null) return Task.CompletedTask;
        CloseAllPopovers();
        portalKey = null;
        return InvokeAsync(StateHasChanged);
    }

    public async ValueTask DisposeAsync()
    {
        if (timerHooked) Timer.Changed -= OnTimerChanged;
        if (colsReady) { try { await JS.InvokeVoidAsync("ipopCols.off", rootRef); } catch { } }
        if (portalKey is not null)
        {
            try { await JS.InvokeVoidAsync("ipop.menuDrop"); } catch { }
        }
        selfRef?.Dispose();
    }

    // ---- v2 helpers ----
    private IReadOnlyList<ProjectStatusOptionDto> Opts => StatusOptions.Count > 0 ? StatusOptions : ProjectStatusUi.StageDefaults;
    private ProjectStatusOptionDto OptionOf(ProjectTaskDto t) => ProjectStatusUi.Resolve(t, Opts);
    private static string Css(string? c) => ProjectStatusUi.SafeColor(c);
    private static string ShortDate(DateTime d) => d.ToString("d MMM", System.Globalization.CultureInfo.InvariantCulture);

    private static (DateTime Start, DateTime End)? RangeOf(IEnumerable<ProjectTaskDto> items)
    {
        var dates = items.SelectMany(t => new[] { t.StartDate, t.DueDate }).Where(d => d.HasValue).Select(d => d!.Value).ToList();
        return dates.Count == 0 ? null : (dates.Min(), dates.Max());
    }

    private static string BlockedTitle(ProjectTaskDto t) =>
        "Waiting on: " + string.Join(", ", (t.DependsOn ?? []).Where(d => d.Status != "done").Select(d => d.Title));

    private async Task PickStatus(ProjectTaskDto task, ProjectStatusOptionDto option)
    {
        if (ReadOnly) return;
        CloseAllPopovers();
        await OnStatusChangeDirect.InvokeAsync((task, option.Stage, ProjectStatusUi.RealId(option)));
    }

    private async Task EditStatuses()
    {
        CloseAllPopovers();
        await OnEditStatuses.InvokeAsync();
    }

    private async Task ToggleDone(ProjectTaskDto t)
    {
        if (ReadOnly) return;
        var target = t.Status == "done" ? "todo" : "done";
        var opt = ProjectStatusUi.FirstOfStage(Opts, target);
        CloseAllPopovers();
        await OnStatusChangeDirect.InvokeAsync((t, target, opt is null ? null : ProjectStatusUi.RealId(opt)));
    }

    private Guid? openMoreTaskId;
    private void ToggleMoreMenu(Guid taskId)
    {
        var prev = openMoreTaskId;
        CloseAllPopovers();
        if (prev != taskId) openMoreTaskId = taskId;
    }

    private async Task RunMore(Func<Task> action)
    {
        CloseAllPopovers();
        await action();
    }
}
