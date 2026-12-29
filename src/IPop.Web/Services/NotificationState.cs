using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.JSInterop;
using IPop.Application.Notifications;
using IPop.Application.Realtime;

namespace IPop.Web.Services;

/// <summary>
/// Model notifikasi yang digunakan oleh shell (TopBar Bell Popover & Floating Banner).
/// </summary>
public record ShellNotificationItem(
    Guid Id,
    string Type,
    string Title,
    string Body,
    string? Source,
    DateTime At,
    bool IsRead,
    string Priority = "normal",
    string? TargetUrl = null,
        DateTime? SnoozedUntil = null);

/// <summary>
/// Model banner melayang bergaya macOS yang aktif di layar.
/// </summary>
public class ShellNotificationBanner
{
    public Guid Id { get; }
    public ShellNotificationItem Item { get; }
    public DateTime CreatedAt { get; }
    public bool IsPaused { get; set; }
    /// No timer: it goes when the person closes it (the summary).
    public bool Stays { get; init; }
    /// The copy this banner offers to download (KeptEditNotice); null for every other banner.
    public Guid? KeptEdit { get; init; }
    /// The running meeting this missed invitation offers to join; null for every other banner.
    public Guid? JoinMeeting { get; init; }
    public CancellationTokenSource Cts { get; } = new();
    /// The running check whether that meeting can still be joined (NotificationState.MissedRing).
    internal CancellationTokenSource? Watch { get; set; }

    public ShellNotificationBanner(Guid id, ShellNotificationItem item)
    {
        Id = id;
        Item = item;
        CreatedAt = DateTime.UtcNow;
    }
}

/// <summary>
/// Client-side notification state for the shell — the unread count behind the bell
/// badge in MainLayout, live floating banners, and recent notifications feed.
/// Connects to /hubs/notification and reacts to "notificationReceived" pushes.
/// </summary>
public partial class NotificationState : IDisposable
{
    private readonly AuthState _auth;
    private readonly HttpClient _http;

    private readonly IJSRuntime? _js;
    private readonly TimeProvider _time;
    private HubConnection? _hub;
    private IDisposable? _changedSub, _meetingChangedSub;
    private IDisposable? _chatRoomsChangedSub, _chatRoomReadSub;
    private readonly NotifierHereProbe _notifier;
    private readonly SoundPrefsSync _sounds;
    private CancellationTokenSource? _resyncCts;

    private readonly List<ShellNotificationItem> _recentNotifications = [];
    public IReadOnlyList<ShellNotificationItem> RecentNotifications => _recentNotifications;

    private readonly List<ShellNotificationBanner> _activeBanners = [];
    public IReadOnlyList<ShellNotificationBanner> ActiveBanners => _activeBanners;

    public int UnreadCount { get; private set; }
    /// The wait before the last scheduled re-read (tests).
    internal TimeSpan ResyncDelay { get; private set; }
    public bool IsLoading { get; private set; }
    public bool IsConnected => _hub?.State == HubConnectionState.Connected;

    public event Action? UnreadChanged;
    public event Action? NotificationsChanged;
    /// Raised when an inbox resync completes without changing UnreadCount, so /notifications still refreshes.
    public event Action? InboxSynced;
    public event Action? BannersChanged;
    /// Di-raise setiap LoadPreferencesAsync selesai — komponen shell (MainLayout)
    /// memuat ulang preferensi lokal (badge) tanpa menunggu remount.
    public event Action? PreferencesChanged;

    public NotificationState(AuthState auth, HttpClient http, ToastService toasts, IJSRuntime js, TimeProvider? time = null)
    {
        _auth = auth;
        _http = http;

        _js = js;
        _time = time ?? TimeProvider.System;
        _notifier = new NotifierHereProbe(auth, time);
        _sounds = new SoundPrefsSync(auth, js);
        _auth.SignedOut += () => _ = SignOutResetAsync();
    }

    /// Sign-out: the hub still carries the old account's token; drop it with its bell and banners.
    private async Task SignOutResetAsync()
    {
        await DisposeHubAsync();
        foreach (var b in _activeBanners.ToList())
        {
            try { b.Cts.Cancel(); b.Cts.Dispose(); } catch { }
        }
        _activeBanners.Clear();
        _recentNotifications.Clear();
        UnreadCount = 0;
        _prefs = NotificationPrefs.Empty;
        _notifier.Reset();
        ResetChatPopupsOnSignOut();
        ResetFocus();
        BannersChanged?.Invoke();
        UnreadChanged?.Invoke();
        NotificationsChanged?.Invoke();
    }

    public async Task ConnectAsync()
    {
        if (_hub != null) return;
        if (!_auth.IsAuthenticated || _auth.IsSuspended) return;

        var baseUrl = _http.BaseAddress!;
        var hubUrl = new Uri(baseUrl, "hubs/notification");

        _hub = new HubConnectionBuilder()
            .WithUrl(hubUrl, o => o.AccessTokenProvider = _auth.HubAccessTokenAsync)
            .WithAutomaticReconnect(HubRetry.Policy())
            .Build();

        _hub.On<NotificationDeliveryState>("notificationReceived", OnNotificationReceived);
        _hub.On<NotificationDigest>("notificationDigest", digest => _ = OnDigestAsync(digest));
        // The sound picks were changed on another browser / PC: take them over.
        _hub.On("soundsChanged", () => _ = _sounds.PullAsync());
        _hub.On("focusChanged", OnFocusChangedElsewhere);
        // Read/cleared in another tab of this user (app hub) → re-fetch the bell and reconcile popups.
        _changedSub ??= _auth.On(RealtimeEvents.NotificationsChanged, OnNotificationsChangedSignal);
        _meetingChangedSub ??= _auth.On<Guid>(RealtimeEvents.MeetingChanged, RecheckMissedRings);
        _chatRoomsChangedSub ??= _auth.On(RealtimeEvents.ChatRoomsChanged, OnChatRoomsChangedSignal);
        _chatRoomReadSub ??= _auth.On<Guid, DateTime>(RealtimeEvents.ChatRoomRead, OnChatRoomReadSignal);

        var hub = _hub;
        _hub.Reconnecting += _ => Task.CompletedTask;
        // Anything pushed while disconnected was missed: re-seed count + recent list.
        _hub.Reconnected += _ => { ScheduleResync(); OnFocusChangedElsewhere(); RecheckMissedRings(Guid.Empty); return Task.CompletedTask; };
        _hub.Closed += ex =>
        {
            _ = HubRetry.RunAsync(hub, () => _hub == hub && _auth.IsAuthenticated && !_auth.IsSuspended, () => { ScheduleResync(); RecheckMissedRings(Guid.Empty); });
            return Task.CompletedTask;
        };

        try
        {
            await _hub.StartAsync();
            await LoadPreferencesAsync();
            _ = LoadFocusAsync();
            _ = _notifier.RefreshAsync();
            _ = _sounds.PullAsync();
        }
        catch
        {
            _ = HubRetry.RunAsync(hub, () => _hub == hub && _auth.IsAuthenticated && !_auth.IsSuspended,
                () => { ScheduleResync(); _ = LoadPreferencesAsync(); _ = LoadFocusAsync(); });
        }
    }

    public async Task LoadRecentAsync(int limit = 6)
    {
        if (!_auth.IsAuthenticated) return;
        IsLoading = true;
        NotificationsChanged?.Invoke();
        try
        {
            var res = await _auth.GetAsync<InboxListResultDto>($"/api/notifications/v1/inbox?page=1&pageSize={limit}");
            if (res != null)
            {
                _recentNotifications.Clear();
                foreach (var item in res.Items)
                {
                    _recentNotifications.Add(new ShellNotificationItem(
                        item.Id,
                        item.Type,
                        item.Title,
                        item.Body,
                        item.Source,
                        item.At.Kind == DateTimeKind.Utc ? item.At.ToLocalTime() : item.At,
                        item.IsRead,
                        item.Priority ?? "normal",
                        item.TargetUrl));
                }
                var prevUnread = UnreadCount;
                SetUnread(res.UnreadGroups ?? res.UnreadCount);
                if (UnreadCount == prevUnread) InboxSynced?.Invoke();
            }
        }
        catch
        {
            // best-effort
        }
        finally
        {
            IsLoading = false;
            NotificationsChanged?.Invoke();
        }
    }

    /// Debounced (300ms) re-fetch: a "mark all read" in another tab, or a reconnect burst,
    /// becomes one inbox request rather than several.
    private void ScheduleResync() => ScheduleResync(TimeSpan.FromMilliseconds(300));

    /// A push can go to everybody at once: its re-read waits a random second or three, so the tabs do not all ask together.
    private void ScheduleResync(TimeSpan delay)
    {
        _resyncCts?.Cancel();
        var cts = _resyncCts = new CancellationTokenSource();
        ResyncDelay = delay;
        _ = Task.Delay(delay, cts.Token).ContinueWith(async t =>
        {
            if (t.IsCanceled || !_auth.IsAuthenticated) return;
            await LoadRecentAsync(Math.Max(6, _recentNotifications.Count));
        }, TaskScheduler.Default);
    }

    /// Set while practising: real notifications are counted by the practice bar, not shown.
    public Action? PracticeHold { get; set; }

    /// Settings → Notifications → Sounds: save the picks to the account (the Notifier on every PC follows).
    public Task SaveSoundsAsync(int volume, Dictionary<string, string> map) => _sounds.PushAsync(volume, map);

    /// The Notifier on this PC plays the sound; the banner (and bell) stay. Test hook for BIGIS 71.
    internal Task RefreshNotifierPresenceAsync() => _notifier.RefreshAsync();

    /// Set by MeetingRingCard: is this invitation (by its title) the one ringing now?
    internal Func<string?, bool>? InviteShownAsRing { get; set; }
    private NotificationDeliveryState? _heldInvite;

    /// The ring is over. <paramref name="missed"/> = the meeting nobody answered for: its banner shows now, with Join, and stays
    /// until the person closes it or the meeting can no longer be joined (they were not looking for 30 seconds). Null = answered: no banner.
    internal void ReleaseHeldInvite(Guid? missed)
    {
        if (_heldInvite is not { } held) return;
        _heldInvite = null;
        if (missed is not { } meeting) return;
        _missedRing = meeting;
        try { OnNotificationReceived(held); }
        finally { _missedRing = null; }
    }
    private Guid? _missedRing;

    internal void OnNotificationReceived(NotificationDeliveryState delivery)
    {
        if (PracticeHold is { } hold) { hold(); return; }
        _notifier.RefreshIfStale();
        // The bell counts groups, and news may join one that is already counted: only the server knows. From zero it
        // is one for certain (a page opening its target right away must see it), the rest comes with the re-read.
        if (UnreadCount == 0) SetUnread(1);
        ScheduleResync(TimeSpan.FromMilliseconds(Random.Shared.Next(1000, 3000)));

        var type = ClassifyEventType(delivery.EventType ?? "system");
        var item = new ShellNotificationItem(
            delivery.RequestId,
            type,
            string.IsNullOrWhiteSpace(delivery.Title) ? "New Notification" : delivery.Title,
            delivery.Body ?? "You received a new notification.",
            delivery.Channel,
            DateTime.Now,
            false,
            delivery.Priority ?? "normal",
            delivery.TargetUrl);

        // Prepend to recent list
        _recentNotifications.RemoveAll(x => x.Id == item.Id);
        _recentNotifications.Insert(0, item);
        if (_recentNotifications.Count > 10)
        {
            _recentNotifications.RemoveAt(_recentNotifications.Count - 1);
        }
        NotificationsChanged?.Invoke();

        if (IsChatEventType(delivery.EventType) && TryExtractChatRoomId(delivery.TargetUrl) is { } chatRoomId)
        {
            HandleIncomingChatDelivery(delivery, chatRoomId);
            return;
        }

        // The ring card says it already: the banner waits, and shows when the ring was missed.
        if (delivery.EventType == "meeting.invited" && InviteShownAsRing?.Invoke(delivery.Title) == true) { _heldInvite = delivery; return; }

        // Add to floating banners queue (max 3 concurrent) — kecuali preferensi membisukan.
        // Prioritas diteruskan agar AllowImportant bisa menembus jam senyap untuk "high".
        var suppress = ShouldSuppress(delivery.EventType ?? "system", delivery.TargetUrl, item.Priority);
        // Busy: no banner or sound; the bell still counts it. Emergencies always break through.
        if (suppress || (_auth.IsBusy && !IsEmergency(delivery.EventType))) return;

        // The banner is the single on-screen surface for incoming notifications; toasts are
        // reserved for feedback on the user's own actions, so the two never duplicate.
        // Unsaved edits wait on screen until the person closes the card or has the copy.
        var keptEdit = KeptEditNotice.Is(delivery.EventType) ? KeptEditNotice.IdOf(delivery.TargetUrl) : null;
        AddBanner(Masked(delivery.HideContent ? Hidden(item, delivery.EventType) : item), stays: keptEdit is not null || _missedRing is not null, keptEdit, _missedRing);
        if (delivery.Sound == "none") return;   // a KPI mail: shown, not heard
        var (module, urgent) = SoundFor(delivery.EventType, item.Priority);
        if (delivery.Sound == "long") PlaySound("ipopSound.playFor", module, urgent, true);   // URGENT: heard longer
        else PlaySound("ipopSound.playFor", module, urgent);
    }

    /// A banner shows what the lists show: passcodes and passwords are hidden in its title and text before it is made.
    private static ShellNotificationItem Masked(ShellNotificationItem item) => item with
    {
        Title = PasscodeMask.Title(item.Title),
        Body = PasscodeMask.Body(NotificationPreview.Of(item.Body, item.TargetUrl)),
    };

    /// Hide content: the pop-up says who or which app, not what. The list and the page still show it.
    private static ShellNotificationItem Hidden(ShellNotificationItem item, string? eventType)
    {
        var (title, body) = NotificationHiddenText.Of(eventType, item.TargetUrl, item.Title, item.Body);
        return item with { Title = title, Body = body };
    }

    internal static bool IsEmergency(string? eventType) =>
        string.Equals(eventType, "chat.emergency", StringComparison.OrdinalIgnoreCase);

    /// Which module sound an event plays (js/sounds.js), and whether it is the louder variant.
    internal static (string Module, bool Urgent) SoundFor(string? eventType, string? priority)
    {
        var e = (eventType ?? "").ToLowerInvariant();
        var high = string.Equals(priority, "high", StringComparison.OrdinalIgnoreCase);
        if (e is "chat.mention" or "chat.emergency" || e.StartsWith("note.mention")) return ("mention", false);
        if (e.StartsWith("chat.")) return (e.Contains("group") ? "group" : "dm", false);
        if (e.StartsWith("mail.")) return ("mail", false);
        if (e.StartsWith("meeting.")) return ("meeting", e == "meeting.reminder");
        if (e.StartsWith("project.") || e.StartsWith("task.")) return ("project", false);
        if (e.StartsWith("news.") || e.StartsWith("memo."))
            return ("announce", e is "memo.mandatory" or "news.condolence" || (high && e.StartsWith("memo.")));
        if (e.StartsWith("note.")) return ("notes", false);
        if (e.StartsWith("ticket.")) return ("tickets", false);
        return ("system", false);
    }

    private void PlaySound(string fn, params object?[] args)
    {
        if (!_prefs.PlaySound || _js is null) return;
        // The iPop Notifier on this same PC already plays the module sound for this event: one event, one sound.
        // (The soft "tick" for the conversation on screen is not a notification, the Notifier never plays it.)
        if (fn != "ipopSound.playFor") { Invoke(fn, args); return; }
        if (_notifier.Settled) { if (!_notifier.IsHere) Invoke(fn, args); return; }
        // First sound since the page loaded and the Notifier has not been asked yet: wait for the answer (max 1 s).
        PendingSound = PlayAfterProbeAsync(fn, args);
    }

    /// The sound that is waiting for the first Notifier probe (completed otherwise); tests await it instead of sleeping.
    internal Task PendingSound { get; private set; } = Task.CompletedTask;

    private async Task PlayAfterProbeAsync(string fn, object?[] args)
    {
        if (!await _notifier.IsHereAfterFirstAnswerAsync(TimeSpan.FromSeconds(1))) Invoke(fn, args);
    }

    private void Invoke(string fn, object?[] args) =>
        _ = _js!.InvokeVoidAsync(fn, args).AsTask().ContinueWith(_ => { }, TaskScheduler.Default);


    public async Task MarkReadAsync(Guid requestId)
    {
        if (requestId == DigestBannerId) { DismissBanner(requestId); return; }   // a summary, not a notification
        var idx = _recentNotifications.FindIndex(n => n.Id == requestId);
        if (idx >= 0 && !_recentNotifications[idx].IsRead)
        {
            _recentNotifications[idx] = _recentNotifications[idx] with { IsRead = true };
            NotificationsChanged?.Invoke();
        }

        DismissBanner(requestId);

        try
        {
            var res = await _auth.SendAsync(HttpMethod.Post, $"/api/notifications/v1/notifications/{requestId}/read", new { });
            // The count drops only when nothing else in its group is unread.
            if (res.IsSuccessStatusCode) ScheduleResync();
        }
        catch
        {
            // best-effort
        }
    }

    /// A module opened the item a notification points at (kind: chat | mail | calendar | meeting |
    /// task | project | news | note). The server marks matching notifications read; skip the
    /// round-trip when nothing is unread, and re-fetch the bell only when something changed.
    public async Task MarkReadByTargetAsync(string kind, Guid id)
    {
        if (kind == "meeting") CloseMissedRing(id);
        if (!_auth.IsAuthenticated || id == Guid.Empty || UnreadCount == 0) return;
        try
        {
            var res = await _auth.SendAsync(HttpMethod.Post, "/api/notifications/v1/read-by-target", new { kind, id });
            if (!res.IsSuccessStatusCode) return;
            var body = await res.Content.ReadFromJsonAsync<ReadByTargetResult>();
            if (body?.Updated > 0) ScheduleResync();
        }
        catch
        {
            // best-effort
        }
    }

    private sealed record ReadByTargetResult(int Updated);

    public async Task MarkAllReadAsync()
    {
        if (UnreadCount == 0 && _recentNotifications.All(n => n.IsRead)) return;

        for (int i = 0; i < _recentNotifications.Count; i++)
        {
            _recentNotifications[i] = _recentNotifications[i] with { IsRead = true };
        }
        SetUnread(0);
        NotificationsChanged?.Invoke();

        foreach (var b in _activeBanners.ToList())
        {
            DismissBanner(b.Id);
        }
        DismissNotificationBackedChatPopups();

        try
        {
            await _auth.SendAsync(HttpMethod.Post, "/api/notifications/v1/inbox/read-all", new { });
        }
        catch
        {
            // best-effort
        }
    }

    public void SetUnread(int unread)
    {
        if (UnreadCount == unread) return;
        UnreadCount = unread;
        UnreadChanged?.Invoke();
    }


    /// Session moved to another tab (SessionLockState); ConnectAsync resumes.
    public Task DisconnectAsync() => DisposeHubAsync();

    private async Task DisposeHubAsync()
    {
        _resyncCts?.Cancel();
        _changedSub?.Dispose(); _changedSub = null;
        _meetingChangedSub?.Dispose(); _meetingChangedSub = null;
        _chatRoomsChangedSub?.Dispose(); _chatRoomsChangedSub = null;
        _chatRoomReadSub?.Dispose(); _chatRoomReadSub = null;
        if (_hub is null) return;
        try { await _hub.DisposeAsync(); } catch { }
        _hub = null;
    }

    public void Dispose()
    {
        foreach (var b in _activeBanners.ToList())
        {
            try { b.Cts.Cancel(); b.Cts.Dispose(); } catch { }
        }
        _activeBanners.Clear();
        DisposeChatPopups();
        _ = DisposeHubAsync();
    }

    private record InboxListResultDto(
        IReadOnlyList<InboxItemRowDto> Items,
        int TotalCount,
        int UnreadCount,
        int Page,
        int PageSize,
        int? UnreadGroups = null);

    private record InboxItemRowDto(
        Guid Id,
        string Type,
        string Title,
        string Body,
        string Source,
        DateTime At,
        bool IsRead,
        string Priority,
        string? TargetUrl = null,
        DateTime? SnoozedUntil = null,
        Guid? ActorId = null,
        string? ActorName = null);
}
