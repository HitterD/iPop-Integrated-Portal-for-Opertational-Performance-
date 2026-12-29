using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.JSInterop;
using IPop.Application.Notifications;
using IPop.Application.Realtime;

namespace IPop.Web.Services;

/// The floating banners and their timers; chat messages go to the popup stack (NotificationState.ChatPopup).
public partial class NotificationState
{
    // ── Incoming chat banners ──
    // Chat messages are popup-only (never the bell/inbox), one card per room.
    // Mentions and emergencies are skipped here because the server already sends them as
    // chat.mention / chat.emergency notifications (and those break through room mute).
    public const string ChatMessageType = "chat.message";
    private DateTime _lastChatSound = DateTime.MinValue;

    /// The open conversation is only on screen while the route is /chat or /chat/{thatRoom}.
    internal static bool IsChatRoomPath(string path, Guid roomId)
    {
        var p = (path ?? "").Split('?', '#')[0].TrimEnd('/').ToLowerInvariant();
        return p == "/chat" || p == $"/chat/{roomId:D}";
    }

    public void ShowChatMessage(IncomingChatMessage m, string currentPath)
        => HandleIncomingChatMessage(m, currentPath);

    /// Opening a room means its messages are being read — drop that room's card.
    public void ClearChatBanner(Guid roomId) => DismissChatPopup(roomId);

    private void AddBanner(ShellNotificationItem item, bool stays = false, Guid? keptEdit = null, Guid? joinMeeting = null)
    {
        // A newer copy of the same document: one card, not two that stay.
        if (keptEdit is not null && _activeBanners.FirstOrDefault(b => b.KeptEdit == keptEdit) is { } older) DismissBanner(older.Id);
        // Rung and missed twice for one meeting: one card.
        if (joinMeeting is { } meeting) CloseMissedRing(meeting);
        while (_activeBanners.Count >= 3)
        {
            // The oldest that would leave by itself anyway; one that stays (the summary) is not pushed out by newer ones.
            var oldest = _activeBanners.FirstOrDefault(b => !b.Stays) ?? _activeBanners[0];
            DismissBanner(oldest.Id);
        }

        var banner = new ShellNotificationBanner(item.Id, item) { Stays = stays, KeptEdit = keptEdit, JoinMeeting = joinMeeting };
        _activeBanners.Add(banner);
        BannersChanged?.Invoke();

        if (!stays) _ = StartBannerTimer(banner, 5000);
        if (joinMeeting is not null) WatchMissedRing(banner);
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
            BannersChanged?.Invoke();
        }
    }
}
