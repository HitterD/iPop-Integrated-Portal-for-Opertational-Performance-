using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.JSInterop;
using IPop.Application.Notifications;
using IPop.Application.Realtime;

namespace IPop.Web.Services;

/// The floating banners: chat cards (one per room) and the banner timers.
public partial class NotificationState
{
    // ── Incoming chat banners ──
    // Chat messages are banner-only (never the bell/inbox) and fold into one card per room:
    // a second message updates that card to "N new messages" instead of stacking another.
    // Mentions and emergencies are skipped here because the server already sends them as
    // chat.mention / chat.emergency notifications (and those break through room mute).
    public const string ChatMessageType = "chat.message";
    private readonly Dictionary<Guid, (Guid BannerId, int Count)> _chatBanners = [];
    private DateTime _lastChatSound = DateTime.MinValue;

    internal static bool ShouldBannerChat(IncomingChatMessage m, string currentPath)
        => !m.RoomMuted && !m.MentionsMe
           && m.Message.Type is not ("system" or "emergency")
           && !(m.IsActiveRoom && IsChatRoomPath(currentPath, m.Message.RoomId));

    /// The open conversation is only on screen while the route is /chat or /chat/{thatRoom}.
    internal static bool IsChatRoomPath(string path, Guid roomId)
    {
        var p = (path ?? "").Split('?', '#')[0].TrimEnd('/').ToLowerInvariant();
        return p == "/chat" || p == $"/chat/{roomId:D}";
    }

    public void ShowChatMessage(IncomingChatMessage m, string currentPath)
    {
        if (PracticeHold is not null) return;
        _notifier.RefreshIfStale();
        if (!ShouldBannerChat(m, currentPath))
        {
            // A message landing in the conversation on screen gets only a soft tick.
            if (IsTickChat(m, currentPath) && !ShouldSuppress(ChatMessageType, $"/chat/{m.Message.RoomId:D}") && !_auth.IsBusy) PlaySound("ipopSound.play", "tick");
            return;
        }
        if (ShouldSuppress(ChatMessageType, $"/chat/{m.Message.RoomId:D}") || _auth.IsBusy) return;

        var roomId = m.Message.RoomId;
        var count = 1;
        if (_chatBanners.TryGetValue(roomId, out var existing) && _activeBanners.Any(b => b.Id == existing.BannerId))
        {
            count = existing.Count + 1;
            DismissBanner(existing.BannerId);
        }

        var item = BuildChatItem(m, count);
        _chatBanners[roomId] = (item.Id, count);
        AddBanner(item);

        // One chime per burst, not per message.
        if (DateTime.UtcNow - _lastChatSound > TimeSpan.FromSeconds(3))
        {
            _lastChatSound = DateTime.UtcNow;
            PlaySound("ipopSound.playFor", m.Room is { Type: "group" } ? "group" : "dm", false);
        }
    }

    /// The message is for the open conversation the user is looking at (not muted, not a mention or
    /// emergency — those come as their own notification with the mention sound).
    internal static bool IsTickChat(IncomingChatMessage m, string currentPath)
        => !m.RoomMuted && !m.MentionsMe
           && m.Message.Type is not ("system" or "emergency")
           && m.IsActiveRoom && IsChatRoomPath(currentPath, m.Message.RoomId);

    internal static ShellNotificationItem BuildChatItem(IncomingChatMessage m, int count)
    {
        var msg = m.Message;
        var isGroup = m.Room is { Type: "group" };
        var name = isGroup
            ? (string.IsNullOrWhiteSpace(m.Room!.Name) ? "Group" : m.Room.Name!)
            : (m.Room?.RecipientName ?? msg.SenderName);
        var preview = IPop.Application.Chat.Mentions.MentionPlainText.Project(msg.Content ?? "", 120);
        if (string.IsNullOrWhiteSpace(preview))
            preview = msg.Attachments.Count > 0 ? "Sent an attachment" : "New message";
        var body = isGroup || m.Room is null ? $"{msg.SenderName}: {preview}" : preview;
        var title = count > 1 ? $"{name} · {count} new messages" : name;
        return new ShellNotificationItem(Guid.NewGuid(), ChatMessageType, title, body, "chat",
            DateTime.Now, true, "normal", $"/chat/{msg.RoomId:D}");
    }

    /// Opening a room means its messages are being read — drop that room's card.
    public void ClearChatBanner(Guid roomId)
    {
        if (_chatBanners.Remove(roomId, out var entry)) DismissBanner(entry.BannerId);
    }

    public static bool IsLocalOnly(ShellNotificationItem item) => item.Type == ChatMessageType;

    private void AddBanner(ShellNotificationItem item)
    {
        while (_activeBanners.Count >= 3)
        {
            var oldest = _activeBanners[0];
            DismissBanner(oldest.Id);
        }

        var banner = new ShellNotificationBanner(item.Id, item);
        _activeBanners.Add(banner);
        BannersChanged?.Invoke();

        _ = StartBannerTimer(banner, 5000);
    }

    private async Task StartBannerTimer(ShellNotificationBanner banner, int durationMs)
    {
        try
        {
            await Task.Delay(durationMs, banner.Cts.Token);
            while (banner.IsPaused && !banner.Cts.Token.IsCancellationRequested)
            {
                await Task.Delay(500, banner.Cts.Token);
            }
            if (!banner.Cts.Token.IsCancellationRequested)
            {
                await FlyToBell(banner.Id);
                DismissBanner(banner.Id);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// Timed-out banners fly into the topbar bell before they're removed (js/notif-fly.js).
    private async Task FlyToBell(Guid id)
    {
        if (_js is null) return;
        try
        {
            await _js.InvokeAsync<bool>("ipopNotifFly.fly", id.ToString()).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch { }
    }

    public void PauseBanner(Guid id)
    {
        var banner = _activeBanners.FirstOrDefault(b => b.Id == id);
        if (banner != null)
        {
            banner.IsPaused = true;
        }
    }

    public void ResumeBanner(Guid id)
    {
        var banner = _activeBanners.FirstOrDefault(b => b.Id == id);
        if (banner != null)
        {
            banner.IsPaused = false;
        }
    }

    public void DismissBanner(Guid id)
    {
        var banner = _activeBanners.FirstOrDefault(b => b.Id == id);
        if (banner != null)
        {
            try
            {
                banner.Cts.Cancel();
                banner.Cts.Dispose();
            }
            catch { }
            _activeBanners.Remove(banner);
            foreach (var room in _chatBanners.Where(kv => kv.Value.BannerId == id).Select(kv => kv.Key).ToList())
                _chatBanners.Remove(room);
            BannersChanged?.Invoke();
        }
    }
}
