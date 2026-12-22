using IPop.Application.Realtime;
using System.Net.Http.Json;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

/// Dashboard live updates and direct actions.
/// Live: a changed sidebar badge (chat, mail, calls, tickets, news, notifications) or calendar re-reads /api/dashboard.
/// Many people keep this page open and one group message changes a badge for all of them, so reads are spread out,
/// spaced (<see cref="LiveGap"/>) and skipped while the tab is hidden.
/// Rows never move under the pointer or the keyboard: new ones wait behind an "n new" button.
public partial class Dashboard
{
    [Inject] private BadgeState Badges { get; set; } = default!;

    private const int AttentionTop = 5;
    private static readonly string[] WatchedBadges = ["chat", "mail", "calls", "tickets", "news", "notif"];
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);

    private readonly CancellationTokenSource lifetime = new();
    private readonly List<IDisposable> liveSubs = [];
    private readonly Queue<DateTime> liveReads = new();
    private readonly HashSet<string> fresh = [], entering = [], working = [], finished = [];
    private Dictionary<string, int> bumps = [];
    private Dictionary<string, int> seenBadges = [];
    private DashboardDto? held;
    private DotNetObjectReference<Dashboard>? selfRef;
    private DateTime loadedAt;
    private int loadTurn;
    private bool painted, showAll, liveQueued, dirty, stopped;
    private string announce = "";

    private void StartLive()
    {
        seenBadges = ReadBadges();
        Badges.Changed += OnBadgesChanged;
        liveSubs.Add(Auth.On(RealtimeEvents.CalendarChanged, QueueLive));
        liveSubs.Add(Auth.On<Guid>(RealtimeEvents.MeetingChanged, _ => QueueLive()));
        _ = TickAsync();
    }

    private void StopLive()
    {
        stopped = true;
        Badges.Changed -= OnBadgesChanged;
        foreach (var s in liveSubs) s.Dispose();
        lifetime.Cancel();
        if (selfRef is not null) { _ = StopWatchAsync(); selfRef.Dispose(); }
    }

    private async Task WatchTabAsync()
    {
        selfRef = DotNetObjectReference.Create(this);
        await JS.InvokeVoidAsync("ipopDash.watch", selfRef);
    }

    private async Task StopWatchAsync() { try { await JS.InvokeVoidAsync("ipopDash.unwatch"); } catch (Exception) { /* the page is going away */ } }

    /// "Starts in 4 min" and Join follow the clock.
    private async Task TickAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try { while (await timer.WaitForNextTickAsync(lifetime.Token)) if (data?.Agenda.Count > 0) await InvokeAsync(StateHasChanged); }
        catch (OperationCanceledException) { }
    }

    private Dictionary<string, int> ReadBadges() => WatchedBadges.ToDictionary(k => k, k => Badges[k]);

    private void OnBadgesChanged()
    {
        var now = ReadBadges();
        var before = seenBadges;
        if (WatchedBadges.All(k => now[k] == before[k])) return;
        seenBadges = now;
        // The shell seeds the badges right after sign-in: that says nothing the page doesn't already show.
        if (before.Values.All(v => v == 0) && data is { } d && now["chat"] == d.Kpis.ChatUnread && now["mail"] == d.Kpis.MailUnread
            && now["tickets"] <= d.Attention.Count(a => a.Kind == "ticket") && now["calls"] <= d.Kpis.MissedCalls && now["notif"] == 0) return;
        QueueLive();
    }

    /// Time between two live reads: quick when little happens, wide while a busy group chat keeps changing the badge.
    internal static TimeSpan LiveGap(int readsInLastMinute) => TimeSpan.FromSeconds(readsInLastMinute < 4 ? 3 : 15);

    private void QueueLive()
    {
        if (liveQueued || stopped) return;
        liveQueued = true;
        _ = InvokeAsync(async () =>
        {
            try
            {
                while (liveReads.TryPeek(out var old) && DateTime.UtcNow - old > TimeSpan.FromMinutes(1)) liveReads.Dequeue();
                var wait = LiveGap(liveReads.Count) - (DateTime.UtcNow - loadedAt);
                var spread = TimeSpan.FromMilliseconds(Random.Shared.Next(250, 1200));
                await Task.Delay(wait > spread ? wait : spread, lifetime.Token);
                liveQueued = false;
                if (await JsBoolAsync("ipopDash.hidden")) { dirty = true; return; }
                liveReads.Enqueue(DateTime.UtcNow);
                await LoadAsync(live: true);
            }
            catch (OperationCanceledException) { }
            finally { liveQueued = false; }
        });
    }

    [JSInvokable]
    public void OnTabVisible()
    {
        if (!dirty && DateTime.UtcNow - loadedAt < StaleAfter) return;
        dirty = false;
        QueueLive();
    }

    private async Task<bool> JsBoolAsync(string fn, params object?[] args)
    {
        try { return await JS.InvokeAsync<bool>(fn, args); }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException) { return false; }
    }

    // ── Applying a fresh payload ──

    private async Task ApplyAsync(DashboardDto next, bool live, bool own)
    {
        var old = data;
        painted = old is not null;
        entering.Clear();
        if (old is null || !(live || own)) { data = next; held = null; StateHasChanged(); return; }

        var newAtt = NewAttention(old, next);
        var newChats = NewChats(old, next);
        var grown = Grown(old.Kpis, next.Kpis);
        held = null;
        if (live && !Phone.IsPhone)
        {
            var holdAtt = newAtt.Count > 0 && await JsBoolAsync("ipopDash.busy", "att");
            var holdChat = newChats.Count > 0 && await JsBoolAsync("ipopDash.busy", "chat");
            if (stopped) return;
            if (holdAtt || holdChat)
            {
                held = next;
                next = next with { Attention = holdAtt ? old.Attention : next.Attention, Chats = holdChat ? old.Chats : next.Chats };
                if (holdAtt) newAtt = [];
                if (holdChat) newChats = [];
            }
        }
        data = next;
        entering.UnionWith(newAtt); entering.UnionWith(newChats);
        entering.UnionWith(next.MyTasks.Select(t => TaskKey(t.Id)).Except(old.MyTasks.Select(t => TaskKey(t.Id))));
        if (live) { fresh.UnionWith(newAtt); fresh.UnionWith(newChats); Bump(grown); Announce(old, next, newChats, newAtt); }
        StateHasChanged();
    }

    private static List<string> NewAttention(DashboardDto old, DashboardDto next) =>
        next.Attention.Select(AttKey).Except(old.Attention.Select(AttKey)).ToList();

    /// Conversations with a message I haven't read that wasn't there before (not my own message sent elsewhere).
    private static List<string> NewChats(DashboardDto old, DashboardDto next) =>
        next.Chats.Where(c => c.Unread > (old.Chats.FirstOrDefault(o => o.Id == c.Id)?.Unread ?? 0)
                && c.LastMessageAt > (old.Chats.FirstOrDefault(o => o.Id == c.Id)?.LastMessageAt ?? DateTime.MinValue))
            .Select(c => ChatKey(c.Id)).ToList();

    private static Dictionary<string, int> Grown(KpisDto old, KpisDto next) =>
        new[] { ("mail", next.MailUnread - old.MailUnread), ("chat", next.ChatUnread - old.ChatUnread),
                ("tasks", next.OpenTasks - old.OpenTasks), ("missed", next.MissedCalls - old.MissedCalls) }
            .Where(x => x.Item2 > 0).ToDictionary(x => x.Item1, x => x.Item2);

    private void Bump(Dictionary<string, int> grown)
    {
        if (grown.Count == 0) return;
        bumps = grown;
        _ = InvokeAsync(async () =>
        {
            try { await Task.Delay(2500, lifetime.Token); } catch (OperationCanceledException) { return; }
            if (ReferenceEquals(bumps, grown)) { bumps = []; StateHasChanged(); }
        });
    }

    /// One short sentence for screen readers per live change.
    private void Announce(DashboardDto old, DashboardDto next, List<string> chats, List<string> att)
    {
        if (att.Count > 0 && next.Attention.FirstOrDefault(a => AttKey(a) == att[0]) is { } a) announce = a.Title;
        else if (chats.Count > 0 && next.Chats.FirstOrDefault(c => ChatKey(c.Id) == chats[0]) is { } c) announce = $"New message from {c.Name}";
        else if (next.Kpis.MailUnread > old.Kpis.MailUnread) announce = $"{next.Kpis.MailUnread} unread mail";
    }

    private int HeldCount(string card) => held is not { } h || data is not { } d ? 0
        : card == "att" ? NewAttention(d, h).Count : NewChats(d, h).Count;

    /// Shows the rows that waited: on "n new", or once the pointer left the card (unless the keyboard is still in it).
    private async Task Release(string card, bool force = false)
    {
        if (HeldCount(card) == 0) return;
        if (!force && await JsBoolAsync("ipopDash.busy", card)) return;
        if (held is not { } h || data is not { } d) return;
        var keys = card == "att" ? NewAttention(d, h) : NewChats(d, h);
        entering.Clear(); entering.UnionWith(keys); fresh.UnionWith(keys);
        data = card == "att" ? d with { Attention = h.Attention } : d with { Chats = h.Chats };
        StateHasChanged();
    }

    private void Seen(string key) => fresh.Remove(key);

    // ── Rows ──

    private static string TaskKey(Guid id) => $"task-{id:N}";
    private static string ChatKey(Guid id) => $"chat-{id:N}";
    private static string AttKey(AttentionDto a) => a.Kind + "-" + (a.RefId is { } id ? id.ToString("N") : a.Title + a.Sub);

    private string RowClass(string key) => string.Join(' ', new[]
    {
        fresh.Contains(key) ? "fresh" : null, entering.Contains(key) ? "enter" : null,
        working.Contains(key) ? "work" : null, finished.Contains(key) ? "done" : null,
    }.Where(x => x is not null));

    /// What can be done right here comes first, then what needs opening.
    private IEnumerable<AttentionDto> AttentionRows => (data?.Attention ?? []).OrderBy(a => a.Kind switch
    {
        "missed-call" => 0, "ticket" => 1, "overdue" => 2, "mention" => 3, "note" => 4, _ => 5,
    });

    private bool IsDirect(AttentionDto a) => a.Kind switch
    {
        "missed-call" => a.PeerUserId is not null,
        "ticket" => true,
        "overdue" => OverdueTask(a) is not null,
        _ => false,
    };

    private TaskDto? OverdueTask(AttentionDto a) => a.RefId is { } id ? data?.MyTasks.FirstOrDefault(t => t.Id == id) : null;

    private string CtaOf(AttentionDto a) => a.Kind == "overdue" && IsDirect(a) ? "Complete" : a.Cta;

    private static string AttIcon(string kind) => kind switch
    {
        "ack" => "megaphone",
        "missed-call" => "phone-missed",
        "ticket" => "life-buoy",
        "mention" or "note" => "at-sign",
        _ => "alarm-clock",
    };

    private static string AttModule(string kind) => kind switch
    {
        "ack" => "m-memo",
        "missed-call" => "m-call",
        "ticket" => "m-tickets",
        "mention" => "m-mention",
        "note" => "m-notes",
        _ => "m-project",
    };

    // ── Actions ──

    private async Task OpenAttention(AttentionDto a)
    {
        var key = AttKey(a);
        if (a.Kind == "missed-call" && a.PeerUserId is { } peerId)
        {
            if (!working.Add(key)) return;
            try
            {
                var room = await CallSvc.CreateAsync(peerId.ToString("D"));
                if (room is not null) Nav.NavigateTo("/calls");
            }
            finally { working.Remove(key); }
            return;
        }
        if (a.Kind == "overdue" && OverdueTask(a) is { } task) { await CompleteTask(task); return; }
        Nav.NavigateTo(a.Url);
    }

    /// Ticks the task (it shows done at once), then folds its rows away and offers Undo.
    private async Task CompleteTask(TaskDto t)
    {
        string[] keys = [TaskKey(t.Id), $"overdue-{t.Id:N}"];
        if (!finished.Add(keys[0])) return;
        finished.Add(keys[1]);
        try
        {
            var shown = Task.Delay(380);
            string? error = null;
            var recurs = false;
            try
            {
                using var res = await MoveAsync(t.Id, new { status = "done" });
                if (res.IsSuccessStatusCode) recurs = (await res.Content.ReadFromJsonAsync<MovedTask>())?.NextRecurringTaskId is not null;
                else error = CompleteError(await ErrorCodeAsync(res));
            }
            catch (HttpRequestException) { error = CompleteError(null); }
            if (stopped) return;
            if (error is not null) { Toasts.Show(error, ToastKind.Error); return; }

            // Undoing would leave the next occurrence behind, so a recurring task only reports what happened.
            if (recurs) Toasts.Show($"“{t.Title}” completed. The next one has been created.", ToastKind.Success);
            else Toasts.ShowUndo($"“{t.Title}” completed", () => UndoComplete(t), icon: "circle-check");
            await shown;
            try { await JS.InvokeVoidAsync("ipopDash.leave", (object)keys); } catch (JSException) { }
            if (data is { } d)
                data = d with
                {
                    MyTasks = d.MyTasks.Where(x => x.Id != t.Id).ToList(),
                    Attention = d.Attention.Where(x => !(x.Kind == "overdue" && x.RefId == t.Id)).ToList(),
                };
        }
        finally { finished.ExceptWith(keys); }
        await LoadAsync(own: true);
    }

    private async Task UndoComplete(TaskDto t)
    {
        var ok = false;
        try { using var res = await MoveAsync(t.Id, new { status = t.Status, statusOptionId = t.StatusOptionId }); ok = res.IsSuccessStatusCode; }
        catch (HttpRequestException) { }
        if (!ok) { Toasts.Show("Couldn't reopen the task.", ToastKind.Error); return; }
        if (!stopped) await LoadAsync(own: true);
    }

    private Task<HttpResponseMessage> MoveAsync(Guid taskId, object body) => Auth.SendAsync(HttpMethod.Post, $"/api/projects/tasks/{taskId}/move", body);

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage res)
    {
        try { return (await res.Content.ReadFromJsonAsync<MoveError>())?.Code; }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException) { return null; }
    }

    internal static string CompleteError(string? code) => code switch
    {
        "unmet_dependencies" => "This task waits for other tasks. Finish those first.",
        "forbidden" => "You can't complete this task. Ask the project owner.",
        "task_not_found" => "This task no longer exists.",
        _ => "Couldn't complete the task.",
    };

    private record MovedTask(Guid? NextRecurringTaskId);
    private record MoveError(string? Code);
}
