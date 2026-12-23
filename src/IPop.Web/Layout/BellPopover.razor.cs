using IPop.Application.Notifications;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace IPop.Web.Layout;

/// Reads GET /api/notifications/v1/groups while open. The title and text it keeps of a row are already masked, so the
/// popover never shows a passcode or password; the row's link is kept as it is.
public partial class BellPopover : IDisposable
{
    private const int Rows = 6;

    [Inject] private AuthState Auth { get; set; } = default!;
    [Inject] private NotificationState Notifs { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    [Parameter] public bool Open { get; set; }
    /// The number on the bell: groups with something unread, as the page counts them.
    [Parameter] public int Unread { get; set; }
    [Parameter] public bool ShowBadge { get; set; } = true;
    [Parameter] public EventCallback OnToggle { get; set; }
    [Parameter] public EventCallback OnClose { get; set; }

    private sealed record Row(string Key, DateTime UpTo, string Module, string Colour, string Icon, string Title, string Text,
        DateTime At, bool Unread, int New, int Updates, IReadOnlyList<string> Tags, string Target);

    private List<Row>? rows;
    private bool failed;
    private bool wasOpen;
    private int loadSeq;
    /// While we change or re-read things ourselves, the bell's signals are ours: one load follows at the end.
    private int busy;

    protected override void OnInitialized()
    {
        Notifs.UnreadChanged += OnInboxChanged;
        Notifs.InboxSynced += OnInboxChanged;
    }

    protected override async Task OnParametersSetAsync()
    {
        if (Open == wasOpen) return;
        wasOpen = Open;
        if (!Open) return;
        busy++;
        try
        {
            // The bell is re-read too: it may have missed something while the tab slept.
            var bell = Notifs.LoadRecentAsync();
            await LoadAsync();
            await bell;
        }
        finally { busy--; }
    }

    private void OnInboxChanged()
    {
        if (!Open || busy > 0) return;
        _ = InvokeAsync(async () => { await LoadAsync(); StateHasChanged(); });
    }

    private async Task LoadAsync()
    {
        var seq = ++loadSeq;
        List<Row>? fresh = null;
        try
        {
            var res = await Auth.GetResultAsync<Notifications.GroupListDto>($"/api/notifications/v1/groups?view=all&size={Rows}");
            if (res.IsOk && res.Value?.Items is { } items) fresh = items.Select(Notifications.ToItem).Select(ToRow).ToList();
        }
        catch { }
        if (seq != loadSeq) return;
        if (fresh is not null) rows = fresh;
        // A reload that failed leaves good rows where they are.
        failed = fresh is null && rows is not { Count: > 0 };
    }

    private static Row ToRow(Notifications.NotificationItemDto n)
    {
        var module = NotificationModules.For(n.EventType, n.Title, n.TargetUrl);
        var (label, colour) = n.Category switch
        {
            "mention" => ("Mention", "mention"),
            "chat" => ("Chat", "chat"),
            "mail" => ("Mail", "mail"),
            "tickets" => ("iDesk", "tickets"),
            "task" => ("Tasks", "project"),
            "meeting" when n.EventType == "call.missed" => ("Calls", "meeting"),
            "meeting" when n.EventType.StartsWith("calendar.") => ("Calendar", "calendar"),
            "meeting" => ("Meetings", "meeting"),
            "news" when n.EventType.StartsWith("memo.") => ("Memo", "memo"),
            "news" => ("News", "news"),
            _ => (module.Label, module.Key),
        };
        return new(n.Key, n.AtUtc, label, colour, Notifications.IconOf(n), Notifications.Masked(Notifications.RowTitle(n), title: true),
            Notifications.Preview(n), n.At, !n.IsRead, Notifications.NewCount(n), n.UpdateCount, n.Tags,
            OpenTarget.Safe(Notifications.TargetOf(n) ?? "/notifications"));
    }

    private async Task<bool> ActAsync(string action, Row row)
    {
        try
        {
            using var res = await Auth.SendAsync(HttpMethod.Post, "/api/notifications/v1/groups/actions", new { action, keys = new[] { row.Key }, upTo = row.UpTo });
            return res.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    private async Task OpenRow(Row row)
    {
        await OnClose.InvokeAsync();
        Nav.NavigateTo(row.Target);   // straight there; the read mark follows
        if (row.Unread && await ActAsync("read", row)) _ = Notifs.LoadRecentAsync();
    }

    private Task RowKey(KeyboardEventArgs e, Row row) => e.Key is "Enter" or " " ? OpenRow(row) : Task.CompletedTask;

    private async Task Done(Row row)
    {
        if (!await ActAsync("done", row))
        {
            Toasts.Show("Couldn’t mark as done.", ToastKind.Error);
            return;
        }
        rows?.RemoveAll(r => r.Key == row.Key);
        Toasts.ShowUndo("Marked as done", () => InvokeAsync(async () =>
        {
            if (!await ActAsync("undone", row)) Toasts.Show("Couldn’t undo that.", ToastKind.Error);
            await RefreshAsync();
        }), icon: "check");
        await RefreshAsync();
    }

    private async Task MarkRead(Row row)
    {
        if (!await ActAsync("read", row))
        {
            Toasts.Show("Couldn’t update notification status.", ToastKind.Error);
            return;
        }
        if (rows?.FindIndex(r => r.Key == row.Key) is >= 0 and var at) rows[at] = row with { Unread = false };
        await RefreshAsync();
    }

    /// The bell takes its number from the server, the list its next rows.
    private Task RefreshAsync() => ThenLoadAsync(() => Notifs.LoadRecentAsync());

    private async Task ThenLoadAsync(Func<Task> change)
    {
        busy++;
        try { await change(); }
        finally { busy--; }
        if (Open) await LoadAsync();
        StateHasChanged();
    }

    // The bell announces zero before the request is done: the list is read once, after it.
    private Task MarkAllRead() => ThenLoadAsync(Notifs.MarkAllReadAsync);

    private async Task OpenCentre()
    {
        await OnClose.InvokeAsync();
        Nav.NavigateTo("/notifications");
    }

    protected override async Task OnAfterRenderAsync(bool firstRender) => await JS.InvokeVoidAsync("ipop.icons");

    public void Dispose()
    {
        Notifs.UnreadChanged -= OnInboxChanged;
        Notifs.InboxSynced -= OnInboxChanged;
    }
}
