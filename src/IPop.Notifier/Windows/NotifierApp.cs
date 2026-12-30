using System.Text.Json.Nodes;
using IPop.Notifier.Core;

namespace IPop.Notifier.Windows;

/// The tray app: icon + menu, sign-in, live feed, popups, Inbox, Settings, ICT Devices, links and self-update.
public sealed partial class NotifierApp : ApplicationContext
{
    private readonly SessionStore store = new();
    private readonly LocalState state = LocalState.Load();
    private readonly IPopClient api;
    private readonly SettingsService settings;
    private readonly SoundPrefsService soundPrefs;
    private readonly DeviceReporter device;
    private readonly PopupManager popups;
    private readonly Leaders leaders;
    private ViewerWindow? viewer;
    /// Unread "Needs action" in the Inbox (tray tooltip, taskbar badge).
    private int actUnread;
    private readonly NotifyIcon tray;
    private readonly Control ui = new();
    private readonly System.Windows.Forms.Timer tick = new() { Interval = 5000 };
    /// Bursts (a thread or "Mark all read" echoes one "changed" per call, new notifications arrive together): the
    /// unread counts and the open Inbox reload once, ~500 ms after the last trigger (review M2).
    private readonly System.Windows.Forms.Timer unreadSoon = new() { Interval = 500 };
    private readonly System.Windows.Forms.Timer inboxSoon = new() { Interval = 500 };
    private CancellationTokenSource session = new();
    private Feed? feed;
    private InboxWindow? inbox;
    private SettingsWindow? settingsWindow;
    private DevicesWindow? devices;
    private SignInWindow? signIn;
    private int unread;
    private bool connected;
    private DateTime? lastConnectedAt;
    private bool manualSignOut;
    private readonly ToolStripMenuItem reconnectItem;
    private readonly ToolStripMenuItem devicesItem;
    private readonly ToolStripMenuItem popupsItem;
    private readonly ToolStripMenuItem pendingItem;

    public NotifierApp(string[] args)
    {
        ui.CreateControl();
        api = new IPopClient(store);
        Integration.Api = api;
        settings = new SettingsService(api, state);
        settings.ApplyStartWithWindows();
        soundPrefs = new SoundPrefsService(api, state);
        soundPrefs.ApplyCached();
        Theme.LargeText = settings.Current.TextSize == "large";
        Theme.Mode = settings.Current.Theme;
        Theme.ReducedMotion = settings.Current.Animations == "reduced";
        Theme.FollowWindows();
        device = new DeviceReporter(api);
        leaders = new Leaders(api);
        popups = new PopupManager(api, settings, state, device, leaders) { PageContext = PageContext };
        leaders.Changed += () => Post(() => { popups.RefreshContext(); RefreshUnreadSoon(); });
        BridgedWindow.PreviewRequested += (files, index) => Post(() => ShowViewer(files, index));
        api.SignedOut += () => Post(OnSignedOut);
        api.BeforeSessionChanged = TeardownSessionAsync;
        api.ConfirmAccountSwitch = (nik, name) =>
        {
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Signed in: the current account's notifications and remote sessions end. Signed out: this PC's Notifier was
            // last signed in as someone else (a browser sign-in must never silently become another person).
            var text = api.IsSignedIn
                ? $"Switch iPop Notifier to {name ?? nik}?\nNotifications and remote sessions for the current account will close."
                : $"Switch iPop Notifier to {name ?? nik}?\nThis PC's iPop Notifier was last signed in with another account.";
            Post(() => result.TrySetResult(MessageBox.Show(text, "Switch account", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes));
            return result.Task;
        };
        popups.CountChanged += UpdateTray;
        popups.OpenInbox += () => Post(ShowInbox);
        device.Beat += () => Post(() => { api.WebBaseOverride = device.WebBase; devicesItem!.Visible = device.IctTools; UpdateTray(); });
        settings.Changed += s => Post(() =>
        {
            Theme.LargeText = s.TextSize == "large"; Theme.Mode = s.Theme; Theme.ReducedMotion = s.Animations == "reduced"; UpdateTray();
            // Tiers or VIPs may have changed: open windows and the counts follow, and the VIP names reload.
            popups.RefreshContext();
            if (!api.IsSignedIn || session.IsCancellationRequested) return;
            RefreshUnreadSoon();
            _ = leaders.LoadAsync(session.Token);
        });

        InitRings();
        Toasts.Init();
        Toasts.Open += path => Post(() => OpenIPop(path));
        Toasts.ChatReply += (room, text, quote) => _ = SendChatAsync(room, text, quote);
        Toasts.TicketReply += (ticket, text) => _ = SendTicketReplyAsync(ticket, text);

        var menu = new ContextMenuStrip { ShowImageMargin = false, Font = new Font("Segoe UI", 9.5f) };
        menu.Items.Add(new ToolStripMenuItem($"iPop Notifier · v{AppInfo.Version}") { Enabled = false });
        menu.Items.Add("Open Inbox", null, (_, _) => ShowInbox());
        menu.Items.Add("Open iPop", null, (_, _) => OpenIPop("/dashboard"));
        menu.Items.Add("Show all windows", null, (_, _) => popups.ShowAll());
        // Notifications from while the PC was off, shown one by one: count + "skip" (they stay unread in the Inbox).
        pendingItem = new ToolStripMenuItem("Skip pending notifications (keep unread)", null, (_, _) => popups.SkipBacklog()) { Visible = false };
        menu.Items.Add(pendingItem);
        popupsItem = new ToolStripMenuItem("Pause popups for 1 hour", null, (_, _) => TogglePause());
        menu.Items.Add(popupsItem);
        reconnectItem = new ToolStripMenuItem("Reconnect now", null, (_, _) => _ = ReconnectNowAsync()) { Visible = false };
        menu.Items.Add(reconnectItem);
        menu.Items.Add(new ToolStripSeparator());
        devicesItem = new ToolStripMenuItem("Devices (ICT)", null, (_, _) => ShowDevices()) { Visible = false };
        menu.Items.Add(devicesItem);
        menu.Items.Add("Settings", null, (_, _) => ShowSettings());
        menu.Items.Add("Check for updates", null, (_, _) => _ = CheckNowAsync());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit iPop Notifier", null, (_, _) => Quit());
        menu.Opening += (_, _) => popupsItem.Text = settings.Current.Popups == "on" ? "Pause popups for 1 hour" : "Turn popups back on";

        tray = new NotifyIcon { Icon = AppIcon.Icon, Text = "iPop Notifier", ContextMenuStrip = menu, Visible = true };
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowInbox(); };

        tick.Tick += (_, _) =>
        {
            popups.Release(); ShowPendingDigest(); PinTray();
            // Leaders change rarely (approver chain imports): every 30 minutes is enough.
            if (api.IsSignedIn && leaders.LoadedAt is { } at && DateTime.UtcNow - at > Leaders.Every && !session.IsCancellationRequested)
                _ = leaders.LoadAsync(session.Token);
        };
        tick.Start();
        Microsoft.Win32.SystemEvents.SessionEnding += OnWindowsEnding;
        unreadSoon.Tick += (_, _) => { unreadSoon.Stop(); _ = RefreshUnreadAsync(); };
        inboxSoon.Tick += (_, _) => { inboxSoon.Stop(); if (inbox is { IsDisposed: false, Visible: true }) inbox.Refresh(); };
        syncSoon.Tick += (_, _) => { syncSoon.Stop(); _ = SyncElsewhereAsync(); };

        // Sign-in depends on the saved session only: an update restart (--updated) or a Start menu start keeps it.
        var plan = StartupPlan.Decide(args, api.IsSignedIn);
        if (plan.StartSession) _ = StartSessionAsync();
        if (plan.ShowSignIn) ShowSignIn();
        if (plan.BrowserSignIn) OpenBrowserSignIn();
        // Started by Windows (Run key): open iPop too, once, when this PC wants it (IPopAppLauncher).
        if (plan.OpenIPopAtLogin)
            _ = IPopAppLauncher.RunAtLoginAsync(() => settings.OpenIPopAtLogin, () => api.IsSignedIn, () => feed?.Connected == true, () => api.Web, CancellationToken.None);

        foreach (var a in args.Where(a => a.StartsWith(AppInfo.UrlScheme + ":", StringComparison.OrdinalIgnoreCase)
            || a.StartsWith(AppInfo.FilesScheme + ":", StringComparison.OrdinalIgnoreCase)))
            HandleCommand(a);
        // Every start re-registers the link schemes (an update may move the exe).
        Integration.RegisterUrlScheme();
        _ = UpdateLoopAsync();
    }

    public void Post(Action a)
    {
        if (ui.IsDisposed) return;
        if (ui.InvokeRequired) ui.BeginInvoke(a); else a();
    }

    // ── session ──────────────────────────────────────────────────────────────

    private async Task StartSessionAsync()
    {
        SweepOrphanParts();
        session.Cancel();
        session = new CancellationTokenSource();
        var ct = session.Token;
        var generation = api.Generation;
        Toasts.Account = api.Session?.Server + "|" + api.Session?.Nik + "|" + generation;
        await settings.LoadAsync(ct);
        await soundPrefs.LoadAsync(ct);
        if (ct.IsCancellationRequested || generation != api.Generation || !api.IsSignedIn) return;
        // Before the feed: the first live notification and the backlog already know who is a leader.
        await leaders.LoadAsync(ct);
        if (ct.IsCancellationRequested || generation != api.Generation || !api.IsSignedIn) return;
        _ = device.RunAsync(ct);
        feed = new Feed(api, state);
        feed.Received += n => Post(() => { if (generation != api.Generation || ct.IsCancellationRequested) return; popups.Show(n); RefreshUnreadSoon();
            // A cancelled or changed meeting marks its invitation read without saying so: look at what is on screen.
            if (n.EventType is "meeting.cancelled" or "meeting.updated") SyncSoon(); });
        feed.Backlog += items => Post(() => { if (generation != api.Generation || ct.IsCancellationRequested) return; popups.ShowBacklog(items); RefreshUnreadSoon(); });
        feed.TicketChatRead += refs => Post(() => { foreach (var r in refs) Toasts.RemoveTicket(r); RefreshUnreadSoon(); SyncSoon(); });
        feed.ChatRead += room => Post(() => { if (generation != api.Generation || ct.IsCancellationRequested) return; popups.ChatRead(room); Toasts.RemoveChat(room); state.Toasts.RemoveAll(t => t.Room == room); RefreshUnreadSoon(); SyncSoon(); });
        feed.ReadElsewhere += () => Post(() => { RefreshUnreadSoon(); SyncSoon(); });
        feed.SoundsChanged += () => _ = soundPrefs.LoadAsync(ct);
        feed.Digest += d => Post(() => { if (generation == api.Generation && !ct.IsCancellationRequested) OnDigest(d); });
        feed.FocusChanged += () => Post(() =>
        {
            if (inbox is { IsDisposed: false, Visible: true }) inbox.Refresh();
            if (settingsWindow is { IsDisposed: false }) settingsWindow.FocusChanged();
        });
        feed.ChatToast += t => Post(() => { if (generation == api.Generation && !ct.IsCancellationRequested) OnChatToast(t); });
        feed.Remote += (ev, n) => Post(() => { if (generation == api.Generation && !ct.IsCancellationRequested) OnRemote(ev, n); });
        feed.ReleasePublished += OnReleasePublished;
        feed.ConnectionChanged += c => Post(() =>
        {
            if (generation != api.Generation || ct.IsCancellationRequested) return;
            if (c) lastConnectedAt = DateTime.Now;
            connected = c; UpdateTray(); if (inbox is { IsDisposed: false }) inbox.Connection(c);
            if (c) SyncSoon(); // what happened while the connection was down
            if (c && ringFeed is { } r) _ = r.RefreshAsync(); // a server updated meanwhile may ring now
        });
        StartRings(generation);
        try { await feed.StartAsync(ct); } catch (OperationCanceledException) { }
        SyncSoon(); // toasts from before a restart
        await RefreshUnreadAsync();
    }

    /// Chat ("desktopToast"): Messages tier = a toast as before (none with "Hide Messages toasts"); a leader's or VIP's
    /// message, or an emergency, needs action = its own popup window (chat loader: last messages + inline reply).
    private void OnChatToast(ToastPayload t)
    {
        // Before anything else: also one that stays quiet now (paused, busy) is not caught up later.
        ChatAlerts.MarkRoom(state.ShownChats, t.Url, api.ServerNow);
        state.Save();
        var s = settings.Effective(DateTime.UtcNow);
        var emergency = t.RequireInteraction || t.Tag.StartsWith("emergency:", StringComparison.Ordinal);
        if (!popups.ChatAlertAllowed(t.Url, t.MessageId, emergency)) { Log.Info("chat", "same chat event already shown; skipped"); return; } // a retry, or its @mention / emergency notification
        var n = new Notice(ChatNoticeId(t), "chat", emergency ? "chat.emergency" : "chat.message", t.Title, t.Body,
            emergency ? "high" : "normal", t.Url, DateTime.UtcNow, t.SenderId) { Synthetic = true }.Classified(s, leaders);
        if (n.NeedsAction) { popups.ShowChat(n); return; }
        if (s.HideMessageToasts) return;
        if (s.Popups != "on" || popups.Held(n, s)) return;
        Toasts.ShowChat(t);
        ToastRecord.Remember(state.Toasts, new ToastRecord { Tag = Toasts.TagOf(t.Tag), Room = Toasts.RoomOf(t.Url), At = DateTime.UtcNow });
        state.Save();
        Sounds.Play(Sounds.ForModule(t.Title.Contains(" · ") ? "group" : "dm"), s);
    }

    /// A stable id per chat toast (PopupManager keeps one window per conversation anyway). Not a request id: Synthetic.
    private static Guid ChatNoticeId(ToastPayload t) =>
        new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("chat|" + t.Tag + "|" + t.Url)));

    private async Task SendChatAsync(string room, string text, Guid? quote)
    {
        try
        {
            using var res = await QuotedReply.SendAsync(text, quote, body => api.SendAsync(HttpMethod.Post, $"api/chat/rooms/{room}/messages", body));
            if (!res.IsSuccessStatusCode) Post(() => tray.ShowBalloonTip(4000, "iPop", "Your reply wasn't sent. Open the chat to try again.", ToolTipIcon.Warning));
        }
        catch { Post(() => tray.ShowBalloonTip(4000, "iPop", "Your reply wasn't sent (no connection).", ToolTipIcon.Warning)); }
    }

    /// Reply typed in an iDesk toast: posted to the ticket chat in iDesk as me (requester or assigned agent).
    private async Task SendTicketReplyAsync(string ticket, string text)
    {
        try
        {
            using var res = await api.SendAsync(HttpMethod.Post, $"api/tickets/{ticket}/reply", new { content = text });
            if (res.IsSuccessStatusCode) { Post(() => Toasts.RemoveTicket(ticket)); return; }
            Post(() => tray.ShowBalloonTip(4000, "iDesk", "Your reply wasn't sent. Open the ticket in iDesk to try again.", ToolTipIcon.Warning));
        }
        catch { Post(() => tray.ShowBalloonTip(4000, "iDesk", "Your reply wasn't sent (no connection).", ToolTipIcon.Warning)); }
    }

    /// Unread count from the server, and how many unread threads need action (the Inbox's rule, InboxThreads): the
    /// newest 100 unread, classified here with the settings and leaders (the server doesn't know the person's tiers).
    /// Restarts the 500 ms wait (UI thread): many triggers in a row = one reload.
    private void RefreshUnreadSoon() { unreadSoon.Stop(); unreadSoon.Start(); }

    private async Task RefreshUnreadAsync()
    {
        var n = await api.GetJsonAsync("api/notifications/v1/unread-count");
        if (n?["unread"] is { } u) unread = u.GetValue<int>();
        var act = 0;
        if (unread > 0)
        {
            var page = await (feed ?? new Feed(api, state)).InboxAsync("unread", 1, 100);
            if (page is null) act = actUnread;
            else
            {
                var s = settings.Effective(DateTime.UtcNow);
                // Unread only: in the act tier, or the server says something is owed (an URGENT from a colleague).
                act = InboxThreads.CountNeedsAction(page.Items.Select(i => (i.Id, i.TargetKey, i.TargetUrl, InboxThreads.CountsAsAction(i.TargetKey,
                    i.EventType, Notice.From(i).Classified(s, leaders).NeedsAction, InboxThreads.Owes(i.Needs, i.NeedsResolvedAt, i.NeedsUntil, i.Body, DateTime.UtcNow)))));
            }
        }
        Post(() => { actUnread = act; popups.ActCount = act; UpdateTray(); });
    }

    private int pinTries;
    /// Windows records the tray icon a moment after it first appears; keep trying for about a minute.
    private void PinTray()
    {
        if (pinTries < 0 || pinTries++ > 12) return;
        if (TrayPin.PromoteOnce(SessionStore.Folder)) { pinTries = -1; return; }
        if (!TrayPin.IsWindows11 && pinTries == 2)
        {
            tray.ShowBalloonTip(6000, "iPop Notifier is running", "It lives here in the tray. Click ˄ and drag the iPop icon onto the taskbar to keep it visible.", ToolTipIcon.Info);
            pinTries = -1;
        }
    }

    private void ShowSignIn()
    {
        if (signIn is { IsDisposed: false }) { signIn.Activate(); return; }
        signIn = new SignInWindow(api, settings);
        signIn.SignedIn += () => Post(() => { EndBrowserSignIn(); _ = StartSessionAsync(); tray.ShowBalloonTip(3000, "iPop Notifier", "You're signed in. Notifications will appear here.", ToolTipIcon.Info); });
        signIn.WithBrowser += (again, server) => Post(() => { if (!api.IsSignedIn) api.SignInServer = server; OpenBrowserSignIn(again); });
        signIn.PastedCode += code => Post(() => OnPastedCode(code));
        signIn.BrowserCancelled += () => Post(() => { if (browser is not null) Log.Info("signin", "browser: cancelled, back to employee ID"); EndBrowserSignIn(); });
        signIn.Show();
        signIn.Activate();
    }

    /// Complete teardown before credentials change, even on same-account relinking.
    private async Task TeardownSessionAsync()
    {
        session.Cancel();
        var oldFeed = feed; feed = null;
        if (oldFeed is not null) await oldFeed.StopAsync();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(async () =>
        {
            try
            {
                // End using the old captured token; the normal API refresh gate is already held.
                if (remoteHost is not null)
                {
                    var remoteId = remoteHost.SessionId;
                    await remoteHost.EndAsync("account", notifyServer: false);
                    if (remoteId is { } id) await api.EndRemoteForTransitionAsync(id);
                }
                remoteHost = null;
                StopRings();
                foreach (var pair in viewers.ToList())
                {
                    await api.EndRemoteForTransitionAsync(pair.Key);
                    pair.Value.Close();
                }
                viewers.Clear(); remoteActive = false;
                Toasts.Account = null;
                Toasts.ClearAll();
                popups.CloseAll();
                inbox?.Close(); inbox = null;
                viewer?.Close(); viewer = null;
                leaders.Reset(); actUnread = 0;
                settingsWindow?.Close(); settingsWindow = null;
                devices?.Close(); devices = null;
                CloseRemoteWindows();
                devicesItem.Visible = false;
                device.Reset();
                unread = 0; connected = false;
                state.Shown.Clear(); state.ShownChats.Clear(); state.Held.Clear(); state.Toasts.Clear(); state.LastShownAt = null; state.Digest = null; state.DigestShownAt = null; state.SettingsJson = null; state.HideContent = null;
                soundPrefs.Reset();
                state.Save();
                UpdateTray();
                done.TrySetResult();
            }
            catch (Exception ex) { done.TrySetException(ex); }
        });
        await done.Task;
    }

    /// Tray > Reconnect now: drop the live connection and start it again (the retry timer can wait up to a minute).
    private async Task ReconnectNowAsync()
    {
        if (!api.IsSignedIn) return;
        var old = feed;
        feed = null;
        try { if (old is not null) await old.StopAsync(); } catch { }
        Log.Info("hub", "reconnect requested from the tray");
        await StartSessionAsync();
    }

    private void OnSignedOut()
    {
        session.Cancel();
        _ = feed?.StopAsync();
        StopRings();
        popups.CloseAll();
        inbox?.Hide();
        viewer?.Close(); viewer = null;
        unread = 0; actUnread = 0;
        lastConnectedAt = null;
        UpdateTray();
        // The server ended this session (password changed, 90 days unused): say so. A sign-out the person chose in
        // Settings needs no explanation.
        if (!manualSignOut) tray.ShowBalloonTip(6000, "iPop Notifier", "Your iPop session ended. Sign in again to keep getting notifications.", ToolTipIcon.Warning);
        manualSignOut = false;
        ShowSignIn();
    }

    // ── tray, windows ────────────────────────────────────────────────────────

    private void UpdateTray()
    {
        var s = settings.Current;
        var count = unread;
        connected = feed?.Connected ?? connected;
        var pending = popups.BacklogCount;
        pendingItem.Visible = pending > 0;
        pendingItem.Text = $"Skip {pending} pending notification{(pending == 1 ? "" : "s")} (keep unread)";
        var offline = lastConnectedAt is { } at ? $"reconnecting · last {at:HH:mm}" : "connecting…";
        reconnectItem.Visible = api.IsSignedIn && !connected;
        // 1.5.0: "N need action · M unread" (the tray tooltip holds 63 characters).
        var counts = actUnread > 0 ? $"{actUnread} need action · {count} unread" : count > 0 ? $"{count} unread" : "up to date";
        var status = remoteActive ? "ICT is connected" : !api.IsSignedIn ? "signed out" : !connected ? offline : s.Popups != "on" ? "popups paused · " + counts
            : pending > 0 ? $"{pending} pending · {counts}" : counts;
        var text = "iPop Notifier" + (AppInfo.Flavour.Length > 0 ? " (" + AppInfo.Flavour + ")" : "") + " — " + status;
        tray.Text = text.Length > 63 ? text[..63] : text;
        var old = tray.Icon;
        tray.Icon = remoteActive ? AppIcon.Remote : AppIcon.Tray(count > 0);
        // Only the per-call "unread" icons are ours to free. AppIcon.Icon and AppIcon.Remote are shared: disposing Remote
        // after a session made the NEXT session fail to start with ObjectDisposedException (hotfix 1.8.1).
        if (old is not null && old != tray.Icon && AppIcon.IsDisposable(old)) old.Dispose();
        if (inbox is { IsDisposed: false, Visible: true }) { inboxSoon.Stop(); inboxSoon.Start(); }
    }

    /// What the pages may know to classify (1.5.0): effective tiers per kind, leaders (id, name, department, reason)
    /// and VIPs (id, name, department; ids straight from the settings). Never NIK or position.
    private sealed record Classifying(IReadOnlyDictionary<string, string> Tiers, object Leaders, object Vips, bool HideMessageToasts, bool UrgentBreaksThrough);

    private Classifying PageContext()
    {
        var s = settings.Effective(DateTime.UtcNow);
        var named = leaders.VipList.ToDictionary(p => p.Id);
        return new Classifying(
            s.Tiers,
            leaders.LeaderList.Select(p => new { id = p.Id, name = p.Name, department = p.Department, reason = p.Reason }).ToList(),
            s.Vips.Select(id => new { id, name = named.GetValueOrDefault(id)?.Name, department = named.GetValueOrDefault(id)?.Department }).ToList(),
            s.HideMessageToasts, s.UrgentBreaksThrough);
    }

    private object InboxContext()
    {
        var c = PageContext();
        return new
        {
            name = device.DisplayName ?? api.Session?.Name ?? "",
            // The maximized Inbox's chat pane tells my own messages apart (MessageDto.SenderId, else SenderNik), as the popups do.
            nik = api.Session?.Nik,
            userId = api.UserId,
            unread,
            act = actUnread,
            tiers = c.Tiers,
            leaders = c.Leaders,
            vips = c.Vips,
            popups = settings.Current.Popups == "on",
            held = state.Held,
            ict = device.IctTools,
            connected = feed?.Connected ?? connected,
        };
    }

    private void ShowInbox()
    {
        if (!api.IsSignedIn) { ShowSignIn(); return; }
        if (inbox is null || inbox.IsDisposed)
        {
            inbox = new InboxWindow(api, InboxContext);
            inbox.Command += (type, msg) => Post(() => OnInboxCommand(type, msg));
        }
        inbox.PlaceAtTray();
        inbox.Show();
        inbox.Activate();
        inbox.Refresh();
    }

    private void OnInboxCommand(string type, JsonNode? msg)
    {
        switch (type)
        {
            case "settings": ShowSettings(); break;
            case "devices": ShowDevices(); break;
            case "popups": TogglePause(); break;
            case "openNotice":
                // Re-open a notification from the Inbox as its own window (works for held/missed ones too).
                var n = System.Text.Json.JsonSerializer.Deserialize<InboxItem>(msg?["notice"], IPopClient.Json);
                if (n is null) return;
                state.Shown.Remove(n.Id);
                state.Held.Remove(n.Id);
                // The person asked for this one: it opens as a window whatever Busy/meeting/pause/"Toast" say.
                popups.OpenFromInbox(Notice.From(n));
                break;
        }
    }

    private void TogglePause()
    {
        var s = settings.Current;
        var next = s.Popups == "on" ? s with { Popups = "until", OffUntil = DateTime.UtcNow.AddHours(1) } : s with { Popups = "on", OffUntil = null };
        _ = settings.SaveAsync(next);
    }

    private void ShowSettings()
    {
        if (!api.IsSignedIn) { ShowSignIn(); return; }
        if (settingsWindow is { IsDisposed: false }) { settingsWindow.Activate(); return; }
        settingsWindow = new SettingsWindow(api, settings, () => new
        {
            name = device.DisplayName ?? api.Session?.Name ?? "",
            server = api.Server.ToString(),
            version = AppInfo.Version,
            computer = Environment.MachineName,
            ict = device.IctTools,
        });
        settingsWindow.Devices += () => Post(ShowDevices);
        settingsWindow.SignOut += () => { manualSignOut = true; _ = api.SignOutAsync(); };
        settingsWindow.CheckUpdates += () => _ = CheckFromSettingsAsync();
        settingsWindow.UpdateNow += () => Post(() => { if (updater?.Pending is { } p) ShowUpdate(p); });
        settingsWindow.PopupStyleChanged += () => Post(popups.Restyle);
        settingsWindow.Show();
    }

    private void ShowDevices()
    {
        if (!device.IctTools) return;
        if (devices is { IsDisposed: false }) { devices.Activate(); return; }
        devices = new DevicesWindow(api);
        devices.RemoteRequested += (id, mode) => _ = StartRemoteAsync(id, mode);
        devices.OpenRemoteRequested += () => { if (device.CanRemote) ShowRemoteBook(); };
        devices.Show();
    }

    /// One viewer window for every Preview click (popups, Inbox…), reused while it is open.
    private void ShowViewer(JsonNode files, int index)
    {
        if (!api.IsSignedIn) return;
        if (viewer is { IsDisposed: false }) { viewer.Show(files, index); return; }
        viewer = new ViewerWindow(api, files, index);
        viewer.FormClosed += (_, _) => viewer = null;
        viewer.Show();
        viewer.Activate();
    }

    /// Every notification click lands here; a ticket opens on the iDesk site (TicketLinks).
    private void OpenIPop(string path) => _ = Integration.OpenTargetAsync(api, path);

    /// From a second start or an ipop-notifier:// link:
    ///   ipop-notifier://explorer?nas=spj&amp;path=/sja/SJA SPJ/ICT/a.xlsx → File Explorer (company NAS only)
    ///   ipop-notifier://inbox | show
    public void HandleCommand(string line)
    {
        line = line.Trim().Trim('"');
        if (line is "show" or "--background" || line.Length == 0) { if (line == "show") ShowInbox(); return; }
        if (!Uri.TryCreate(line, UriKind.Absolute, out var u)) return;
        var files = u.Scheme.Equals(AppInfo.FilesScheme, StringComparison.OrdinalIgnoreCase);
        if (!files && !u.Scheme.Equals(AppInfo.UrlScheme, StringComparison.OrdinalIgnoreCase)) return;
        var q = System.Web.HttpUtility.ParseQueryString(u.Query);
        // ipop://open?server=spj&path=… (iPop Files) is the same request as ipop-notifier://explorer?nas=spj&path=…
        var host = files && u.Host.Equals("open", StringComparison.OrdinalIgnoreCase) ? "explorer" : files ? "" : u.Host.ToLowerInvariant();
        switch (host)
        {
            case "explorer":
                if (files) q["nas"] = q["server"];
                var unc = Integration.UncPath(q["nas"] ?? "", q["path"] ?? "");
                if (unc is null || !Integration.OpenInExplorer(unc))
                    tray.ShowBalloonTip(4000, "iPop Notifier", "This link isn't on a company NAS, so it can't open in File Explorer.", ToolTipIcon.Warning);
                break;
            // Since 1.4.2 sign-in never comes in through an ipop-notifier:// link; see OpenBrowserSignIn (loopback).
            case "inbox": ShowInbox(); break;
            case "settings": ShowSettings(); break;
            case "devices": ShowDevices(); break;
            case "remote" when device.CanRemote && q["device"] is null: ShowRemoteBook(); break;
            // ipop-notifier://remote?device=<id>&mode=view — same as Devices → Remote help (the server still checks
            // the ICT role, and the user still has to allow it).
            case "remote" when device.CanRemote && Guid.TryParse(q["device"], out var dev):
                _ = StartRemoteAsync(dev, q["mode"] == "view" ? "view" : "control");
                break;
        }
    }

    // ── updates ──────────────────────────────────────────────────────────────

    private Updater? updater;
    private UpdateWindow? updateWindow;
    private readonly SemaphoreSlim updateKick = new(0, 1);

    /// Checks shortly after start, every 6 hours, and as soon as iPop says a release was published
    /// ("notifierUpdate" on the hub). A new version downloads in the background; then the person is asked
    /// (Update now / Later). <see cref="IPop.Application.Notifier.NotifierUpdatePolicy"/> decides when to ask again,
    /// when to install anyway (after a day, PC idle) and that a mandatory release installs at once.
    private async Task UpdateLoopAsync()
    {
        updater ??= new Updater(api);
        await Task.Delay(TimeSpan.FromSeconds(45));
        var nextCheck = DateTime.MinValue;
        var failures = 0;
        string? failedFor = null;
        while (true)
        {
            // One bad minute (an unexpected error anywhere below) never ends the loop: 1.4.7 would stop checking for
            // updates until the app was restarted.
            try
            {
                // A failed check backs off (1, 5, 15, 60 min); a release announcement or a different account/server
                // than the one that failed checks at once.
                var changed = updater.ContextChanged && updater.ContextKey != failedFor;
                if (DateTime.UtcNow >= nextCheck || kicked || changed)
                {
                    kicked = false;
                    var r = await updater.CheckAsync();
                    if (r == Updater.Result.Failed)
                    {
                        failures++;
                        failedFor = updater.ContextKey;
                        nextCheck = DateTime.UtcNow + IPop.Application.Notifier.NotifierUpdatePolicy.RetryDelay(failures);
                    }
                    else
                    {
                        failures = 0; failedFor = null;
                        nextCheck = DateTime.UtcNow + TimeSpan.FromHours(6);
                    }
                }
                // A call in iPop (browser or phone) counts as busy too: no restart in the middle of it.
                if (updater.Pending is not null)
                    inCall = await IPop.Application.Notifier.NotifierUpdatePolicy.CallStatusIfNeededAsync(updater.NextStep(RemoteBusy()), InCallAsync);
                Post(StepUpdate);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warn("update", "update loop: " + ex.GetType().Name + " " + ex.Message);
            }
            // Re-evaluate every minute (Later timer, idle install); a publish signal wakes it at once.
            await updateKick.WaitAsync(TimeSpan.FromMinutes(1));
        }
    }

    private volatile bool kicked;

    /// iPop published a release: check now (spread over a minute so every PC doesn't download at the same second).
    private void OnReleasePublished()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(1, 60)));
            kicked = true;
            if (updateKick.CurrentCount == 0) try { updateKick.Release(); } catch (SemaphoreFullException) { }
        });
    }

    private bool RemoteBusy() => remoteActive || viewers.Count > 0;
    private bool Busy() => RemoteBusy() || ringWindow is not null || inCall != false;
    private bool? inCall;

    private async Task<bool?> InCallAsync()
    {
        if (!api.IsSignedIn) return false;
        // GetJsonAsync conflates an idle JSON null with HTTP/network errors. Only a successful
        // idle response is safe; unknown status must never restart a call on another device.
        try
        {
            using var res = await api.SendAsync(HttpMethod.Get, "api/calls/active");
            var body = await res.Content.ReadAsStringAsync();
            return IPop.Application.Notifier.NotifierUpdatePolicy.ReadCallStatus((int)res.StatusCode, body);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or System.Text.Json.JsonException)
        {
            Log.Warn("update", "call status unavailable: " + ex.Message);
            return null;
        }
    }

    private void StepUpdate()
    {
        if (updater?.Pending is not { } ready) return;
        switch (updater.NextStep(Busy()))
        {
            case IPop.Application.Notifier.NotifierUpdatePolicy.Step.Ask:
                ShowUpdate(ready);
                break;
            case IPop.Application.Notifier.NotifierUpdatePolicy.Step.InstallNow:
                tray.ShowBalloonTip(4000, "iPop Notifier", $"Updating to {ready.Version}… it restarts by itself.", ToolTipIcon.Info);
                _ = InstallSoonAsync();
                break;
            case IPop.Application.Notifier.NotifierUpdatePolicy.Step.InstallQuietly:
                Log.Info("update", "installing while the PC is idle");
                _ = InstallSoonAsync();
                break;
        }
    }

    private void ShowUpdate(Updater.Ready ready)
    {
        if (updateWindow is { IsDisposed: false }) { updateWindow.Activate(); return; }
        try { updater!.MarkAsked(); }
        catch (Exception ex)
        {
            Log.Warn("update", "could not save prompt timing: " + ex.Message);
            tray.ShowBalloonTip(4000, "iPop Notifier", "Couldn't save the update reminder. Please try again later.", ToolTipIcon.Warning);
            return;
        }
        updater.Asking = true;
        updateWindow = new UpdateWindow(new { version = ready.Version, current = AppInfo.Version, notes = ready.Notes });
        updateWindow.Now += () => _ = InstallSoonAsync(manual: true);
        updateWindow.Later += () =>
        {
            updater.Asking = false;
            try { updater.MarkAsked(); }
            catch (Exception ex) { Log.Warn("update", "could not save Later timing: " + ex.Message); }
        };
        updateWindow.FormClosed += (_, _) => updater.Asking = false;
        updateWindow.Show();
    }

    private bool installing;
    private async Task InstallSoonAsync(bool manual = false)
    {
        if (installing || updater is null) return;
        installing = true;
        try
        {
            await Task.Delay(1500);
            var result = await updater.InstallAndRestartAsync(InCallAsync, RemoteBusy);
            // A manual click can arrive while an automatic install attempt is already checking.
            // Recover any open prompt on a blocked attempt, regardless of who started that attempt.
            if (result != IPop.Application.Notifier.NotifierUpdatePolicy.InstallResult.Installed
                && (manual || updateWindow is { IsDisposed: false }))
                UpdateInstallFeedback(result == IPop.Application.Notifier.NotifierUpdatePolicy.InstallResult.Busy
                    ? "Finish your call or remote help session, then choose Update now again."
                    : "Couldn't confirm whether a call is active. Check your connection, then try again.");
        }
        catch (Exception ex)
        {
            Log.Warn("update", "install failed: " + ex.Message);
            UpdateInstallFeedback("The update couldn't be installed. Please try again later.");
        }
        finally { installing = false; }
    }

    private void UpdateInstallFeedback(string message) => Post(() =>
    {
        updateWindow?.Send(new { type = "installBlocked", message });
        tray.ShowBalloonTip(4000, "iPop Notifier", message, ToolTipIcon.Warning);
    });

    /// Settings › General › About → Check for updates: the answer shows in the row itself (no balloon).
    private async Task CheckFromSettingsAsync()
    {
        updater ??= new Updater(api);
        Updater.Result r;
        try { r = await updater.CheckAsync(); }
        catch (Exception ex) { Log.Warn("update", "check failed: " + ex.Message); r = Updater.Result.Failed; }
        Post(() => settingsWindow?.UpdateResult(r switch
        {
            Updater.Result.NotInstalled => new { state = "notInstalled", version = (string?)null },
            Updater.Result.UpToDate => new { state = "upToDate", version = (string?)AppInfo.Version },
            Updater.Result.Ready when updater.Pending is { } p => new { state = "ready", version = (string?)p.Version },
            _ => new { state = "failed", version = (string?)null },
        }));
    }

    /// Tray → Check for updates.
    private async Task CheckNowAsync()
    {
        updater ??= new Updater(api);
        var r = await updater.CheckAsync();
        Post(() =>
        {
            switch (r)
            {
                case Updater.Result.NotInstalled: tray.ShowBalloonTip(3000, "iPop Notifier", "Updates work in the installed app only.", ToolTipIcon.Info); break;
                case Updater.Result.UpToDate: tray.ShowBalloonTip(3000, "iPop Notifier", $"You have the latest version ({AppInfo.Version}).", ToolTipIcon.Info); break;
                case Updater.Result.Failed: tray.ShowBalloonTip(3000, "iPop Notifier", "Couldn't check for updates right now.", ToolTipIcon.Warning); break;
                case Updater.Result.Ready when updater.Pending is { } p: ShowUpdate(p); break;
            }
        });
    }

    private void Quit()
    {
        tray.Visible = false;
        session.Cancel();
        popups.CloseAll();
        api.TellOffline(); // after the heartbeat stopped
        ExitThread();
    }

    /// Windows shuts down, restarts or signs out: iPop hears now that this PC stops showing notifications. When somebody
    /// cancels it, the heartbeat puts the PC back online.
    private void OnWindowsEnding(object? sender, Microsoft.Win32.SessionEndingEventArgs e)
    {
        device.Hold(TimeSpan.FromMinutes(2));
        api.TellOffline();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Microsoft.Win32.SystemEvents.SessionEnding -= OnWindowsEnding;
            tray.Dispose();
            tick.Dispose();
            ui.Dispose();
        }
        base.Dispose(disposing);
    }
}
