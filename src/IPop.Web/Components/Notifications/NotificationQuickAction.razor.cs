using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using IPop.Application.News;
using IPop.Application.Notifications;
using IPop.Application.Projects;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Components.Notifications;

/// What a notification points at that can be acted on without leaving the list.
public enum QuickKind { Meeting, CalendarEvent, MailInvite, Memo, Task }

public sealed record QuickTarget(QuickKind Kind, Guid Id)
{
    /// Null = the preview offers no action of its own for this row. Decided from the link's target key.
    public static QuickTarget? Of(string eventType, string? targetUrl, string? need, string category)
    {
        if (NotificationTargetKey.Of(targetUrl)?.Split(':', 2) is not [var head, var raw] || !Guid.TryParse(raw, out var id)) return null;
        var invitation = need == NotificationNeed.Rsvp || eventType == "meeting.invited";
        var memo = need == NotificationNeed.Ack || eventType.StartsWith("memo.", StringComparison.Ordinal);
        return head switch
        {
            "meeting" when invitation => new(QuickKind.Meeting, id),
            "event" when invitation => new(QuickKind.CalendarEvent, id),
            "mail" when need == NotificationNeed.Rsvp => new(QuickKind.MailInvite, id),
            "news" when memo => new(QuickKind.Memo, id),
            "task" when category == NotificationCategory.Task => new(QuickKind.Task, id),
            _ => null,
        };
    }
}

public partial class NotificationQuickAction : ComponentBase
{
    [Inject] private AuthState Auth { get; set; } = default!;
    [Inject] private NotificationState Notifs { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    [Parameter, EditorRequired] public QuickTarget Target { get; set; } = default!;
    /// The notification's own text, shown when the module has nothing better to show (already masked).
    [Parameter] public string Excerpt { get; set; } = "";
    /// The person opened this row (it was not just selected for them). Reading a memo counts as reading it in News, so it
    /// is only fetched then.
    [Parameter] public bool Chosen { get; set; }

    private sealed record Meeting(Guid Id, DateTime StartAt, DateTime EndAt, string? Location, string? RoomName, string OrganizerName,
        string Status, List<Attendee>? Attendees, int AcceptCount, int DeclineCount, int PendingCount, string? Agenda);
    private sealed record Attendee(Guid UserId, string RsvpStatus);
    private sealed record CalendarEvent(Guid? MeetingId);
    private sealed record Failure(string? Code);
    private sealed record Line(string Icon, string Text);

    private QuickKind Kind => Target.Kind;
    private bool loading = true;
    private bool busy;
    private bool revealed;
    private string? error;
    private Line? state;
    private Meeting? meeting;
    private NewsDetailDto? memo;
    private ProjectTaskDto? task;
    private bool memoWhole;
    private string shownText = "";
    private string originalText = "";
    private (string Title, IReadOnlyList<NotificationFacts.Row> Rows)? Facts;

    private string Text => revealed ? originalText : shownText;
    private bool HiddenValue => shownText != originalText;
    private bool asked;
    private bool fetched;
    private bool MemoWaits => Kind == QuickKind.Memo && !Chosen && !asked;

    private string? MyAnswer => meeting?.Attendees?.FirstOrDefault(a => a.UserId == Auth.Me?.UserId)?.RsvpStatus;
    private bool CanAnswer => meeting is { Status: "aktif" } m && Utc(m.EndAt) > DateTime.UtcNow && MyAnswer == "pending";
    private bool CanConfirm => memo is { RequiresAcknowledgement: true, IsAcknowledged: false, Status: "published" } && memoWhole;
    private bool CanComplete => task is not null && task.Status != "done";

    protected override async Task OnParametersSetAsync()
    {
        if (fetched) return;
        if (MemoWaits)
        {
            shownText = originalText = Excerpt;
            loading = false;
            return;
        }
        await FetchAsync();
    }

    private async Task FetchAsync()
    {
        fetched = true;
        loading = true;
        await LoadAsync();
        loading = false;
    }

    private Task ReadMemoHere()
    {
        asked = true;
        return FetchAsync();
    }

    private Task LoadAsync() => Kind switch
    {
        QuickKind.Memo => LoadMemo(),
        QuickKind.Task => LoadTask(),
        _ => LoadMeeting(),
    };

    private async Task<T?> Read<T>(string url, string gone) where T : class
    {
        try
        {
            var res = await Auth.GetResultAsync<T>(url);
            if (res.IsOk && res.Value is not null) return res.Value;
            // Not invited any more, deleted, or no longer allowed: say so; anything else can be tried again by reopening.
            state = res.Status is GetStatus.NotFound or GetStatus.Forbidden ? new("info", gone) : new("cloud-off", "Couldn’t load the details.");
        }
        catch { state = new("cloud-off", "Couldn’t load the details."); }
        return null;
    }

    private async Task LoadMeeting()
    {
        const string gone = "This meeting is no longer available to you.";
        var url = Kind == QuickKind.MailInvite ? $"/api/meetings/by-mail/{Target.Id}" : $"/api/meetings/{Target.Id}";
        if (Kind == QuickKind.CalendarEvent)
        {
            if (await Read<CalendarEvent>($"/api/calendar/events/{Target.Id}", gone) is not { MeetingId: { } id }) return;
            url = $"/api/meetings/{id}";
        }
        meeting = await Read<Meeting>(url, gone);
        if (meeting is null) return;

        // A mail already shows its own text.
        shownText = originalText = "";
        if (Kind != QuickKind.MailInvite && !string.IsNullOrWhiteSpace(meeting.Agenda))
            (shownText, originalText) = (PasscodeMask.Body(meeting.Agenda), meeting.Agenda);

        var start = Utc(meeting.StartAt).ToLocalTime();
        var end = Utc(meeting.EndAt).ToLocalTime();
        var waiting = meeting.PendingCount > 0 ? $", {meeting.PendingCount} waiting" : "";
        var declined = meeting.DeclineCount > 0 ? $", {meeting.DeclineCount} declined" : "";
        Facts = ("Meeting", Rows(
            ("When", start.Date == end.Date ? $"{start:ddd d MMM, HH:mm} – {end:HH:mm}" : $"{start:ddd d MMM, HH:mm} – {end:ddd d MMM, HH:mm}"),
            ("Where", PasscodeMask.Title(string.IsNullOrWhiteSpace(meeting.Location) ? meeting.RoomName : meeting.Location)),
            ("Organizer", IPop.Application.PersonName.Display(meeting.OrganizerName)),
            ("Attendees", $"{meeting.AcceptCount} accepted{waiting}{declined}")));

        state = meeting.Status != "aktif" ? new("calendar-x", "This meeting was cancelled.")
            : MyAnswer switch
            {
                "accept" => new("calendar-check", "You accepted this invitation."),
                "maybe" => new("calendar", "You answered maybe."),
                "decline" => new("calendar-x", "You declined this invitation."),
                _ => Utc(meeting.EndAt) <= DateTime.UtcNow ? new("clock", "This meeting is over.") : null,
            };
    }

    private async Task LoadMemo()
    {
        memo = await Read<NewsDetailDto>($"/api/news/{Target.Id}", "This memo is no longer available to you.");
        if (memo is null) { shownText = originalText = Excerpt; return; }

        var html = memo.BodyFormat == "html";
        // Never cut here: what the person confirms must stand above the button.
        var plain = html ? "" : NotificationPlainText.Of(memo.Body);   // a memo made through the API may carry markup
        (shownText, originalText) = html ? MailPreviewText.Both(memo.Body, int.MaxValue) : (PasscodeMask.Body(plain), plain);
        // News lets nobody confirm a memo they did not see: offered here only when the text above is all of it.
        memoWhole = memo.Video is null && memo.Attachments is not { Count: > 0 }
            && !(html && memo.Body.Length > MailPreviewText.MaxHtml) && !((html || plain != memo.Body) && MoreThanText().IsMatch(memo.Body));

        Facts = ("Memo", Rows(
            ("From", IPop.Application.PersonName.Display(memo.AuthorName)),
            ("Confirm before", memo.RequiresAcknowledgement && memo.AckDueAt is { } due ? Utc(due).ToLocalTime().ToString("ddd d MMM") : null)));

        state = !memo.RequiresAcknowledgement || memo.Status != "published" ? null
            : memo.IsAcknowledged ? new("circle-check", "You confirmed this memo.")
            : !memoWhole ? new("info", "This memo has more than text (files, links, pictures or video). Open it to read everything and confirm there.")
            : null;
    }

    /// Markup the plain text would not show: a picture or a file, but also a link, whose address is not in the words.
    [GeneratedRegex(@"<(?:a|img|video|audio|iframe|table|figure|object|embed|svg|canvas)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex MoreThanText();

    private async Task LoadTask()
    {
        task = await Read<ProjectTaskDto>($"/api/projects/tasks/{Target.Id}", "This task is no longer available to you.");
        if (task is null) return;
        var description = task.Description ?? "";
        (shownText, originalText) = description.Contains("</", StringComparison.Ordinal) ? MailPreviewText.Both(description) : (PasscodeMask.Body(description), description);
        Facts = ("Task", Rows(
            ("Status", StatusName(task.Status)),
            ("Due", task.DueDate?.ToString("ddd d MMM")),
            ("Priority", string.IsNullOrWhiteSpace(task.Priority) ? null : char.ToUpperInvariant(task.Priority[0]) + task.Priority[1..]),
            ("Subtasks", task.SubtaskCount > 0 ? $"{task.SubtaskDoneCount} of {task.SubtaskCount} done" : null)));
        state = task.Status == "done" ? new("circle-check", "This task is complete.")
            : task.IsBlocked ? new("lock", "This task waits for other tasks.") : null;
    }

    private static string StatusName(string status) => status switch
    {
        "todo" => "To do", "doing" => "In progress", "review" => "In review", "done" => "Done", _ => status,
    };

    private static IReadOnlyList<NotificationFacts.Row> Rows(params (string Label, string? Value)[] rows) =>
        rows.Where(r => !string.IsNullOrWhiteSpace(r.Value)).Select(r => new NotificationFacts.Row(r.Label, r.Value!)).ToList();

    private static DateTime Utc(DateTime at) => at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : DateTime.SpecifyKind(at, DateTimeKind.Utc);

    /// One action at a time. The buttons stay as they are while it runs, so the keyboard keeps its place.
    private async Task Act(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        error = null;
        try { await action(); }
        finally { busy = false; }
    }

    private async Task<(bool Ok, string? Code, HttpResponseMessage? Response)> Send(string url, object? body)
    {
        try
        {
            var res = await Auth.SendAsync(HttpMethod.Post, url, body);
            if (res.IsSuccessStatusCode) return (true, null, res);
            string? code = null;
            try { code = (await res.Content.ReadFromJsonAsync<Failure>())?.Code; }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException) { }
            return (false, code, res);
        }
        catch (HttpRequestException) { return (false, null, null); }
    }

    private Task Answer(string response) => Act(async () =>
    {
        if (meeting is null) return;
        var (ok, code, _) = await Send($"/api/meetings/{meeting.Id}/rsvp", new { response });
        if (!ok)
        {
            error = code == "not_invited" ? "You are no longer invited to this meeting." : "Couldn’t send your answer. Try again.";
            return;
        }
        Toasts.Show(response == "accept" ? "Invitation accepted" : "Invitation declined", ToastKind.Success);
        await LoadMeeting();
        _ = Notifs.LoadRecentAsync();   // the server has closed what was waiting: the list reads it again
    });

    private Task Confirm() => Act(async () =>
    {
        if (memo is null) return;
        var (ok, code, _) = await Send($"/api/news/{memo.Id}/acknowledge?contentVersion={memo.ContentVersion}", null);
        if (!ok)
        {
            if (code == "post_content_conflict") { await LoadMemo(); error = "The memo changed. Read it again, then confirm."; }
            else error = "Couldn’t confirm the memo. Try again.";
            return;
        }
        Toasts.Show("Memo confirmed", ToastKind.Success);
        await LoadMemo();
        _ = Notifs.LoadRecentAsync();
    });

    private Task Complete() => Act(async () =>
    {
        if (task is null) return;
        var before = task;
        var (ok, code, res) = await Send($"/api/projects/tasks/{before.Id}/move", new { status = "done" });
        if (!ok)
        {
            error = res?.StatusCode == HttpStatusCode.Forbidden ? Pages.Dashboard.CompleteError("forbidden") : Pages.Dashboard.CompleteError(code);
            return;
        }
        ProjectTaskDto? after = null;
        try { after = await res!.Content.ReadFromJsonAsync<ProjectTaskDto>(); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException) { }
        await LoadTask();
        _ = Notifs.LoadRecentAsync();   // Projects has closed what was waiting: the list reads it again

        // Undoing would leave the next occurrence behind, so a recurring task only reports what happened.
        if (after?.NextRecurringTaskId is not null) Toasts.Show("Task completed. The next one has been created.", ToastKind.Success);
        else Toasts.ShowUndo("Task completed", () => InvokeAsync(() => Reopen(before)), icon: "circle-check");
    });

    private async Task Reopen(ProjectTaskDto before)
    {
        var (ok, _, _) = await Send($"/api/projects/tasks/{before.Id}/move", new { status = before.Status, statusOptionId = before.StatusOptionId });
        if (!ok) { Toasts.Show("Couldn’t reopen the task.", ToastKind.Error); return; }
        await LoadTask();
        StateHasChanged();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender) => await JS.InvokeVoidAsync("ipop.icons");
}
