using System.Collections.Concurrent;
using System.Net.Http.Json;
using IPop.Application.Notifier;
using Microsoft.AspNetCore.SignalR.Client;

namespace IPop.Notifier.Core;

/// Live feed from iPop: /hubs/notification ("notificationReceived" for every module incl. iDesk, "desktopToast" for
/// chat messages). After a (re)connect it catches up from the inbox, so a notification that arrived while the PC
/// was asleep or offline still pops up once — and every one stays in the Inbox anyway.
public sealed class Feed(IPopClient api, LocalState state) : IAsyncDisposable
{
    private HubConnection? hub;
    private bool stopped;
    private readonly long generation = api.Generation;
    private bool Current => !stopped && generation == api.Generation;
    /// Where the next catch-up starts, kept from the moment the connection drops: a live notification that arrives
    /// while the catch-up still waits moves LastShownAt past the ones that were missed.
    private DateTime? missedSince;
    /// Chat rooms that alerted live since then: their inbox row has another id, so it would pop up a second time.
    private readonly ConcurrentDictionary<string, bool> liveRooms = new();
    public event Action<Notice>? Received;
    public event Action<ToastPayload>? ChatToast;
    /// A ticket's chat was read or answered (in iPop, iDesk or here): hide its toast. Refs = ticket ids.
    public event Action<IReadOnlyList<string>>? TicketChatRead;
    /// A chat room was read somewhere else (web, phone, this app): hide its popup and toast. Arg = room id (event "chatRead").
    public event Action<string>? ChatRead;
    /// The bell changed (read/unread/deleted): the unread count is stale.
    public event Action? ReadElsewhere;
    /// The account's focus settings changed (web or here): an open Inbox reads its tag filter again.
    public event Action? FocusChanged;
    /// The person picked other notification sounds in iPop (any PC or browser): read them again.
    public event Action? SoundsChanged;
    /// Remote help: "remoteRequest" (this PC is asked), "remoteAnswer" (to the helper), "remoteEnded" (either side).
    public event Action<string, System.Text.Json.Nodes.JsonNode>? Remote;
    public event Action<bool>? ConnectionChanged;
    /// A Notifier release was published (or released to all): check for the update now.
    public event Action? ReleasePublished;
    public bool Connected => hub?.State == HubConnectionState.Connected;

    public async Task StartAsync(CancellationToken ct)
    {
        await StopAsync();
        stopped = false;
        if (generation != api.Generation) return;
        hub = new HubConnectionBuilder()
            .WithUrl(new Uri(api.Server, "hubs/notification"), o => o.AccessTokenProvider = () => api.AccessTokenAsync())
            .WithAutomaticReconnect(new ForeverRetry())
            .Build();
        hub.On<Delivery>("notificationReceived", d =>
        {
            // Read/acknowledged elsewhere (the state echo of a read) is not a new notification.
            if (d.Status is "read" or "acknowledged") return;
            QaLog("notificationReceived " + d.EventType + " " + d.TargetUrl);
            Received?.Invoke(Notice.From(d));
        });
        hub.On<ToastPayload>("desktopToast", t =>
        {
            QaLog("desktopToast " + t.Kind + " " + t.Url);
            if (ChatAlertGate.RoomOf(t.Url) is { } room) liveRooms[room] = true;
            ChatToast?.Invoke(t);
        });
        hub.On<List<string>>("ticketChatRead", refs => { QaLog("ticketChatRead " + string.Join(',', refs)); TicketChatRead?.Invoke(refs); });
        // "chatRead" { roomId }: sent by the server when a room is read on the web / phone. Until the server sends it nothing happens.
        hub.On<System.Text.Json.JsonElement>(ChatReadEvent.Name, e =>
        {
            foreach (var room in ChatReadEvent.RoomsOf(e)) { QaLog("chatRead " + room); ChatRead?.Invoke(room); }
        });
        // Read, unread, deleted or "mark all read" anywhere (iPop tab, phone, this Inbox): only the count changes.
        hub.On("notificationsChanged", () => ReadElsewhere?.Invoke());
        hub.On("soundsChanged", () => { Log.Info("hub", "soundsChanged"); SoundsChanged?.Invoke(); });
        hub.On("focusChanged", async () => { Log.Info("hub", "focusChanged"); await LoadFocusAsync(CancellationToken.None); FocusChanged?.Invoke(); });
        hub.On<System.Text.Json.JsonElement>("notifierUpdate", _ => { Log.Info("hub", "notifierUpdate"); ReleasePublished?.Invoke(); });
        foreach (var ev in new[] { "remoteRequest", "remoteAnswer", "remoteEnded" })
            hub.On<System.Text.Json.JsonElement>(ev, e => { Log.Info("hub", ev); if (System.Text.Json.Nodes.JsonNode.Parse(e.GetRawText()) is { } n) Remote?.Invoke(ev, n); });
        var mine = hub;
        hub.Reconnected += async _ =>
        {
            Log.Info("hub", "reconnected");
            ConnectionChanged?.Invoke(true);
            await Task.Delay(ReconnectDelay.CatchUp(Random.Shared));
            // Dropped again or replaced while waiting: the next connection catches up, from the same point.
            if (Current && ReferenceEquals(hub, mine) && mine.State == HubConnectionState.Connected) await CatchUpAsync(CancellationToken.None);
        };
        hub.Reconnecting += ex => { MarkGap(); Log.Warn("hub", "connection lost" + (ex is null ? "" : ": " + ex.GetType().Name) + "; retrying"); ConnectionChanged?.Invoke(false); return Task.CompletedTask; };
        hub.Closed += async _ =>
        {
            if (!Current || !ReferenceEquals(hub, mine)) return; // an old connection we replaced
            MarkGap();
            Log.Warn("hub", "connection closed; trying again within 30 s");
            ConnectionChanged?.Invoke(false);
            // Closed only after the retry policy gives up or the server refuses; try again quietly.
            await Task.Delay(ReconnectDelay.Spread(30, Random.Shared));
            if (Current && api.IsSignedIn) { try { await StartAsync(CancellationToken.None); } catch { } }
        };

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await hub.StartAsync(ct);
                break;
            }
            catch when (Current && !ct.IsCancellationRequested && api.IsSignedIn)
            {
                await Task.Delay(ReconnectDelay.Spread(5 * (attempt + 1), Random.Shared), ct);
            }
        }
        ConnectionChanged?.Invoke(true);
        Log.Info("hub", "connected to " + api.Server);
        await CatchUpAsync(ct);
    }

    /// While the PC was off or offline: everything still unread that arrived after the app was last running and that
    /// this PC never showed, oldest first, any age. The very first run on a PC only records "now" (no history flood;
    /// it is all in the Inbox). Read elsewhere = not unread any more = not shown.
    public event Action<IReadOnlyList<Notice>>? Backlog;

    private void MarkGap()
    {
        if (missedSince is not null) return; // still not caught up from an earlier drop
        missedSince = state.LastShownAt;
        liveRooms.Clear();
    }

    public async Task CatchUpAsync(CancellationToken ct)
    {
        await LoadFocusAsync(ct);
        if (state.LastShownAt is null)
        {
            state.LastShownAt = DateTime.UtcNow;
            state.Save();
            return;
        }
        var since = missedSince ?? state.LastShownAt.Value;
        missedSince = null;
        var items = new List<InboxItem>();
        // Newest first from the server: page until the items are older than the last one this PC saw.
        for (var page = 1; page <= 20; page++)
        {
            var p = await InboxAsync("unread", page, 100, ct);
            if (p is null)
            {
                if (hub?.State != HubConnectionState.Connected) missedSince = since; // dropped again: keep the point
                return;
            }
            items.AddRange(p.Items);
            if (p.Items.Count < 100 || p.Items.Min(i => i.At.ToUniversalTime()) <= since) break;
        }
        var pending = items.Where(i => i.At.ToUniversalTime() > since && !state.Shown.Contains(i.Id))
            // Mentions and emergencies keep their row: it can be the one that was missed, not the live message.
            .Where(i => !(i.EventType == "chat.message" && ChatAlertGate.RoomOf(i.TargetUrl) is { } room && liveRooms.ContainsKey(room)))
            .OrderBy(i => i.At).Select(i => Notice.From(i)).ToList();
        if (pending.Count > 0) Backlog?.Invoke(pending);
        // Caught up to now: the next gap starts here (live ones move it forward too, in PopupManager.Show).
        var newest = items.Count > 0 ? items.Max(i => i.At.ToUniversalTime()) : since;
        // A live notification may already have moved it further.
        if (newest > since && !(state.LastShownAt >= newest)) { state.LastShownAt = newest; state.Save(); }
    }

    private sealed record Focus(bool HideContent);

    /// Hide content is an account setting and inbox rows don't carry it, so it is read before a catch-up. An older
    /// server (404) hides nothing; offline or on an error the last known value stays, and one never known stays unknown
    /// (the catch-up then shows no content).
    private async Task LoadFocusAsync(CancellationToken ct)
    {
        try
        {
            using var res = await api.SendAsync(HttpMethod.Get, "api/notifications/v1/preferences/focus", null, ct);
            if (!res.IsSuccessStatusCode && res.StatusCode != System.Net.HttpStatusCode.NotFound) return;
            var hide = res.IsSuccessStatusCode && (await res.Content.ReadFromJsonAsync<Focus>(IPopClient.Json, ct))?.HideContent == true;
            if (!Current || state.HideContent == hide) return;
            state.HideContent = hide;
            state.Save();
        }
        catch { }
    }

    public async Task<InboxPage?> InboxAsync(string? status, int page, int size, CancellationToken ct = default)
    {
        try
        {
            using var res = await api.SendAsync(HttpMethod.Get, $"api/notifications/v1/inbox?page={page}&pageSize={size}&summary=false" + (status is null ? "" : "&status=" + status), null, ct);
            return res.IsSuccessStatusCode ? await res.Content.ReadFromJsonAsync<InboxPage>(IPopClient.Json, ct) : null;
        }
        catch { return null; }
    }

    public async Task StopAsync()
    {
        stopped = true;
        if (hub is null) return;
        var h = hub;
        hub = null;
        try { await h.DisposeAsync(); } catch { }
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    /// Debug QA runs only: what arrived, so a test can check the feed (never in Release, never content).
    [System.Diagnostics.Conditional("DEBUG")]
    private static void QaLog(string line)
    {
        if (Environment.GetEnvironmentVariable("IPOP_NOTIFIER_QA_DIR") is not { Length: > 0 }) return;
        try { File.AppendAllText(Path.Combine(SessionStore.Folder, "qa-events.log"), $"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}"); } catch { }
    }

    private sealed class ForeverRetry : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext ctx) => ReconnectDelay.Retry(ctx.PreviousRetryCount, Random.Shared);
    }
}
