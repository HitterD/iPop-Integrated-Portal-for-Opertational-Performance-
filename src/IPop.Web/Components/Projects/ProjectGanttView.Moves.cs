using IPop.Application.Projects;
using Microsoft.JSInterop;

namespace IPop.Web.Components.Projects;

/// Moves reported by js/projects-v2.js once per drop: a bar moved or resized, a milestone moved, or a task without dates
/// dropped on the timeline. Every task move goes through the reschedule preview/apply endpoints and has Undo.
public partial class ProjectGanttView
{
    private bool moving;

    [JSInvokable]
    public Task OnBarClick(string id) => InvokeAsync(async () =>
    {
        if (Guid.TryParse(id, out var g) && (layout?.ByTask.ContainsKey(g) ?? false)) await OnOpenTask.InvokeAsync(g);
        else if (Guid.TryParse(id, out var m) && (dto?.Milestones.Any(x => x.Id == m) ?? false)) { /* milestones have no drawer */ }
    });

    [JSInvokable]
    public Task OnBarMoved(string id, int days, string kind) => InvokeAsync(async () =>
    {
        // One move at a time: a second one would start from the not-yet-reloaded layout and double-apply or race the Undo.
        if (moving) { renderKey++; StateHasChanged(); return; }
        moving = true;
        try { await HandleMovedAsync(id, days, kind); }
        finally { moving = false; }
    });

    /// A task from the Unscheduled section was dropped on the timeline; <paramref name="dayIndex"/> is the day column
    /// (0 = the grid's first day) under the pointer. The server gives the task its span (estimate, else 3 working days).
    [JSInvokable]
    public Task OnUnscheduledDropped(string id, int dayIndex) => InvokeAsync(async () =>
    {
        if (moving) { renderKey++; StateHasChanged(); return; }
        moving = true;
        try { await HandleScheduledAsync(id, dayIndex); }
        finally { moving = false; }
    });

    private async Task HandleMovedAsync(string idText, int days, string kind)
    {
        if (ReadOnly || days == 0 || dto is null || layout is null || !Guid.TryParse(idText, out var id)) { renderKey++; StateHasChanged(); return; }
        CloseToast();
        pendingConflicts.Clear();
        if (kind == "milestone") { await MoveMilestoneAsync(id, days); return; }
        if (!layout.ByTask.TryGetValue(id, out var line) || line.Start is not { } start || line.End is not { } end) { renderKey++; StateHasChanged(); return; }
        var title = line.Title;
        var resize = kind == "resize";
        var newStart = resize ? start : start.AddDays(days);
        DateTime? newDue = resize ? end.AddDays(days) : null;
        if (newDue is { } nd && nd < newStart) { renderKey++; StateHasChanged(); return; }

        var single = new RescheduleRequest(id, Utc(newStart), "single", newDue is { } d1 ? Utc(d1) : null);
        await ProposeAsync(single, resize ? $"Change the finish of \"{E(title)}\"?" : $"Move \"{E(title)}\" {Dist(days)}?",
            _ => resize ? $"Changed the finish of \"<b>{E(title)}</b>\". Nothing else had to move." : $"Moved \"<b>{E(title)}</b>\" {Dist(days)}. Nothing else had to move.",
            applied => $"Moved {applied.Changes.Count} task{(applied.Changes.Count == 1 ? "" : "s")}.",
            resize ? "change the finish" : "move this task");
    }

    private async Task HandleScheduledAsync(string idText, int dayIndex)
    {
        if (ReadOnly || dto is null || layout is null || !Guid.TryParse(idText, out var id)
            || !layout.ByTask.TryGetValue(id, out var line) || line.Kind != GanttLineKind.Unscheduled)
        {
            renderKey++; StateHasChanged(); return;
        }
        CloseToast();
        pendingConflicts.Clear();
        var day = layout.Origin.AddDays(Math.Clamp(dayIndex, 0, layout.TotalDays - 1));
        while (GanttMath.IsWeekend(day)) day = day.AddDays(1);   // the server starts it on the next working day; say that date
        var title = line.Title;
        string Span(ReschedulePreviewDto p) => p.Changes.FirstOrDefault(c => c.TaskId == id) is { } c
            ? $"{GanttMath.FormatLong(c.NewStart)} to {GanttMath.FormatLong(c.NewDue)}" : GanttMath.FormatLong(day);
        await ProposeAsync(new RescheduleRequest(id, Utc(day), "single"), $"Schedule \"{E(title)}\" for {GanttMath.FormatLong(day)}?",
            p => $"Scheduled \"<b>{E(title)}</b>\" for <b>{Span(p)}</b>. Nothing else had to move.",
            p => $"Scheduled \"<b>{E(title)}</b>\" for <b>{Span(p)}</b> and moved {p.Changes.Count - 1} waiting task{(p.Changes.Count == 2 ? "" : "s")}.",
            "schedule this task");
    }

    /// Preview the move; when it breaks links ask "Only this task" / "Move all" (/ Cancel), else apply it straight away.
    /// <paramref name="okMsg"/> and <paramref name="allMsg"/> turn the applied result into the toast text.
    private async Task ProposeAsync(RescheduleRequest single, string head, Func<ReschedulePreviewDto, string> okMsg,
        Func<ReschedulePreviewDto, string> allMsg, string what)
    {
        var prev = await Post<ReschedulePreviewDto>($"/api/projects/{ProjectId}/gantt/reschedule/preview", single);
        if (prev.Value is null) { await Fail(prev.Code, what); return; }

        var known = dto!.Conflicts.Select(c => c.FromTaskId + ">" + c.ToTaskId).ToHashSet();
        var fresh = (prev.Value.Conflicts ?? []).Where(c => !known.Contains(c.FromTaskId + ">" + c.ToTaskId)).ToList();
        if (fresh.Count == 0) { await ApplyAsync(single, okMsg, what); return; }

        var all = single with { Mode = "cascade" };
        var casc = await Post<ReschedulePreviewDto>($"/api/projects/{ProjectId}/gantt/reschedule/preview", all);
        var k = Math.Max(0, (casc.Value?.Changes.Count ?? 1) - 1);
        var newFinish = casc.Value?.NewProjectFinish ?? prev.Value.NewProjectFinish;
        var goLive = newFinish is { } nf && dto.ProjectFinish is { } of && nf.Date != of.Date
            ? $"Go-live moves to <b>{GanttMath.FormatLong(nf)}</b>."
            : newFinish is { } nf2 ? $"Go-live stays on <b>{GanttMath.FormatLong(nf2)}</b>." : "";
        foreach (var c in fresh) pendingConflicts.Add(c.FromTaskId + ">" + c.ToTaskId);
        var waiting = k == 0 ? "It now overlaps a task it waits for." : $"{k} task{(k == 1 ? "" : "s")} waiting for it will move too.";
        ShowToast($"<b>{head}</b><br>{waiting} {goLive}", warn: true, persist: true,
        [
            new ToastAction("Only this task", !DependentsFollow, async () =>
            {
                await ApplyAsync(single, p => okMsg(p).Replace(" Nothing else had to move.", " The dashed red links show what now overlaps."), what);
            }),
            new ToastAction("Move all", DependentsFollow, async () =>
            {
                var goNow = newFinish is { } f ? $" Go-live is now <b>{GanttMath.FormatLong(f)}</b>." : "";
                await ApplyAsync(all, p => allMsg(p) + goNow, what);
            }),
            new ToastAction("Cancel", false, () => { pendingConflicts.Clear(); renderKey++; StateHasChanged(); return Task.CompletedTask; }),
        ]);
        StateHasChanged();
    }

    private async Task ApplyAsync(RescheduleRequest req, Func<ReschedulePreviewDto, string> message, string what)
    {
        busy = true;
        var res = await Post<ReschedulePreviewDto>($"/api/projects/{ProjectId}/gantt/reschedule/apply", req);
        busy = false;
        if (res.Value is null) { await Fail(res.Code, what); return; }
        // Undo puts every touched task back, a task that had no dates included (null dates go back as null).
        var undo = res.Value.Changes.Select(c => new RevertChangeDto(c.TaskId, c.OldStart, c.OldDue)).ToList();
        renderKey++;
        await LoadAsync(true);
        ShowToast(message(res.Value), warn: false, persist: false, [new ToastAction("Undo", false, () => UndoAsync(undo))]);
    }

    private async Task UndoAsync(List<RevertChangeDto> changes)
    {
        var res = await Post<RescheduleRevertResultDto>($"/api/projects/{ProjectId}/gantt/reschedule/revert", new RescheduleRevertRequest(changes));
        renderKey++;
        if (res.Value is null) { await Fail(res.Code, "undo that"); return; }
        await LoadAsync(true);
        ShowToast("Undone.", warn: false, persist: false, [], 1800);
    }

    private async Task MoveMilestoneAsync(Guid id, int days)
    {
        var m = dto?.Milestones.FirstOrDefault(x => x.Id == id);
        if (m is null) { renderKey++; StateHasChanged(); return; }
        var from = m.Date.Date;
        var to = from.AddDays(days);
        var res = await Send(HttpMethod.Patch, $"/api/projects/{ProjectId}/milestones/{id}?localToday={TodayDate:yyyy-MM-dd}", new { DueDate = Utc(to) });
        if (!res.Ok) { await Fail(res.Code, "move this milestone"); return; }
        renderKey++;
        await LoadAsync(true);
        ShowToast($"Moved milestone \"<b>{E(m.Title)}</b>\" to <b>{GanttMath.FormatLong(to)}</b>.", warn: false, persist: false, [new ToastAction("Undo", false, async () =>
        {
            var back = await Send(HttpMethod.Patch, $"/api/projects/{ProjectId}/milestones/{id}?localToday={TodayDate:yyyy-MM-dd}", new { DueDate = Utc(from) });
            renderKey++;
            await LoadAsync(true);
            ShowToast(back.Ok ? "Undone." : "Couldn't undo that.", warn: !back.Ok, persist: false, [], 1800);
        })]);
    }
}
