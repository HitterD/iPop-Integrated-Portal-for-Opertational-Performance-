using System.Net.Http.Json;
using IPop.Application.Chat;

namespace IPop.Web.Services;

/// <summary>
/// Cross-device read-sync reconciliation and real user actions (Reply, Open chat, Mark as read, Snooze)
/// for the bottom-right chat popup stack.
/// </summary>
public partial class NotificationState
{
    private CancellationTokenSource? _chatReconcileCts;
    private bool _reconcileCheckInbox;

    internal Task PendingChatReconcile { get; private set; } = Task.CompletedTask;

    public void PromoteChatPopup(Guid roomId)
    {
        var idx = _chatPopups.FindIndex(p => p.RoomId == roomId);
        if (idx < 0) return;
        if (idx > 0)
        {
            var item = _chatPopups[idx];
            _chatPopups.RemoveAt(idx);
            _chatPopups.Insert(0, item);
        }
        IsChatPopupOthersExpanded = false;
        IsChatPopupReplyActive = false;
        EndChatPopupReply();
        RestartChatPopupTimer();
        ChatPopupsChanged?.Invoke();

        var active = ActiveChatPopup;
        if (active is not null && _auth.IsAuthenticated && active.TotalUnreadCount > active.Messages.Count)
            _ = HydrateUnreadMessagesAsync(active.RoomId, active.TotalUnreadCount);
    }

    public void DismissChatPopup(Guid roomId)
    {
        var idx = _chatPopups.FindIndex(p => p.RoomId == roomId);
        if (idx < 0) return;
        RemoveChatPopupAt(idx);
        OnChatPopupsMutated();
    }

    public void DismissAllChatPopups()
    {
        if (_chatPopups.Count == 0)
        {
            CancelChatPopupTimer();
            return;
        }
        foreach (var p in _chatPopups) BumpRoomClearVersion(p.RoomId);
        _chatPopups.Clear();
        ResetChatPopupInteractionState();
        CancelChatPopupTimer();
        ChatPopupsChanged?.Invoke();
    }

    public async Task<ChatPopupReplyResult> ReplyToChatPopupAsync(Guid roomId, string content)
    {
        var trimmed = (content ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
            return new ChatPopupReplyResult(false, "Message cannot be empty.");
        if (trimmed.Length > 4000)
            return new ChatPopupReplyResult(false, "Message is too long (max 4,000 characters).");

        try
        {
            var res = await _auth.SendAsync(HttpMethod.Post, $"/api/chat/rooms/{roomId:D}/messages",
                new { content = trimmed, idempotencyKey = Guid.NewGuid() });
            if (!res.IsSuccessStatusCode)
            {
                var errMsg = await ReadChatReplyErrorAsync(res);
                return new ChatPopupReplyResult(false, errMsg);
            }
        }
        catch
        {
            return new ChatPopupReplyResult(false, "Couldn't send the reply. Try again.");
        }

        MarkRecentChatReadByRoom(roomId);
        DismissChatPopup(roomId);
        _ = MarkRoomAndNotificationsReadAsync(roomId);
        return new ChatPopupReplyResult(true);
    }

    /// False when the server did not record the read (the popup is still closed).
    public async Task<bool> MarkChatPopupReadAsync(Guid roomId)
    {
        MarkRecentChatReadByRoom(roomId);
        DismissChatPopup(roomId);
        if (!_auth.IsAuthenticated || roomId == Guid.Empty) return true;
        return await MarkRoomAndNotificationsReadAsync(roomId);
    }

    public async Task OpenChatPopupAsync(Guid roomId)
    {
        MarkRecentChatReadByRoom(roomId);
        DismissChatPopup(roomId);
        if (!_auth.IsAuthenticated || roomId == Guid.Empty) return;
        await SendQuietlyAsync(HttpMethod.Post, "/api/notifications/v1/read-by-target", new { kind = "chat", id = roomId });
    }

    /// Hides this chat here and mutes the room on the server (so the other devices follow), never
    /// shortening a longer mute. Emergencies still break through.
    public async Task<ChatPopupSnooze> SnoozeChatPopupAsync(Guid roomId, TimeSpan? duration = null)
    {
        var dur = duration ?? TimeSpan.FromHours(1);
        var untilUtc = _time.GetUtcNow().Add(dur);
        _snoozedChatRooms[roomId] = (untilUtc, false);

        var reqIds = _chatPopups.FirstOrDefault(p => p.RoomId == roomId)?.NotificationRequestIds.ToList() ?? [];
        DismissChatPopup(roomId);

        if (!_auth.IsAuthenticated || roomId == Guid.Empty) return ChatPopupSnooze.Muted;

        var snoozes = reqIds.Select(reqId => SendQuietlyAsync(HttpMethod.Post,
            $"/api/notifications/v1/notifications/{reqId:D}/snooze", new { until = untilUtc.UtcDateTime })).ToList();
        var result = await MuteUnlessLongerAsync(roomId, untilUtc, dur.TotalHours >= 8 ? "8h" : "1h");
        await Task.WhenAll(snoozes);
        return result;
    }

    private async Task<ChatPopupSnooze> MuteUnlessLongerAsync(Guid roomId, DateTimeOffset untilUtc, string duration)
    {
        // The mute endpoint overwrites the expiry. When the current one can't be read (list unavailable,
        // archived room), leave it alone rather than risk turning "forever" into an hour.
        var room = (await FetchChatRoomsAsync()).FirstOrDefault(r => r.Id == roomId);
        if (room is null) return ChatPopupSnooze.MuteFailed;
        if (room.IsMuted && (room.MuteExpiresAt is not { } end || end.ToUniversalTime() >= untilUtc.UtcDateTime))
        {
            _snoozedChatRooms.Remove(roomId);
            return ChatPopupSnooze.KeptLongerMute;
        }
        var applied = await PostExtendOnlyMuteAsync(roomId, duration);
        if (applied is null) return ChatPopupSnooze.MuteFailed;
        if (applied == false)
        {
            _snoozedChatRooms.Remove(roomId);
            return ChatPopupSnooze.KeptLongerMute;
        }
        if (_getRoomById?.Invoke(roomId) is { IsMuted: true }) _snoozedChatRooms.Remove(roomId);
        else _snoozedChatRooms[roomId] = (untilUtc, true);
        return ChatPopupSnooze.Muted;
    }

    /// Null: the call failed. False: the server kept a longer mute. A server without extendOnly ignores it
    /// (and sends no "applied"), which is why the caller checks the room first.
    private async Task<bool?> PostExtendOnlyMuteAsync(Guid roomId, string duration)
    {
        try
        {
            var res = await _auth.SendAsync(HttpMethod.Post, $"/api/chat/rooms/{roomId:D}/mute",
                new { duration, extendOnly = true });
            if (!res.IsSuccessStatusCode) return null;
            return (await res.Content.ReadFromJsonAsync<MuteReplyDto>())?.Applied ?? true;
        }
        catch { return null; }
    }

    private sealed record MuteReplyDto(bool? Applied);

    private async Task<bool> SendQuietlyAsync(HttpMethod method, string url, object body)
    {
        try { return (await _auth.SendAsync(method, url, body)).IsSuccessStatusCode; }
        catch { return false; }
    }

    private async Task<bool> MarkRoomAndNotificationsReadAsync(Guid roomId)
    {
        if (!_auth.IsAuthenticated || roomId == Guid.Empty) return false;
        var room = SendQuietlyAsync(HttpMethod.Post, $"/api/chat/rooms/{roomId:D}/read", new { });
        var rows = SendQuietlyAsync(HttpMethod.Post, "/api/notifications/v1/read-by-target", new { kind = "chat", id = roomId });
        await Task.WhenAll(room, rows);
        if (rows.Result) ScheduleResync();
        return room.Result && rows.Result;
    }

    private void OnNotificationsChangedSignal()
    {
        ScheduleResync();
        ScheduleChatReconcile(checkInbox: true);
    }

    private void OnChatRoomsChangedSignal() => ScheduleChatReconcile(checkInbox: false);

    private void ScheduleChatReconcile(bool checkInbox)
    {
        if (_chatPopups.Count == 0 || !_auth.IsAuthenticated) return;
        _reconcileCheckInbox |= checkInbox;
        CancelChatReconcile();
        var cts = _chatReconcileCts = new CancellationTokenSource();
        PendingChatReconcile = RunScheduledChatReconcileAsync(cts.Token);
    }

    private async Task RunScheduledChatReconcileAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(80), _time, ct);
            if (ct.IsCancellationRequested || _chatPopups.Count == 0 || !_auth.IsAuthenticated) return;
            var checkInbox = _reconcileCheckInbox;
            _reconcileCheckInbox = false;
            await ReconcileChatPopupsReadStateAsync(checkInbox);
        }
        catch (OperationCanceledException) { }
    }

    internal async Task ReconcileChatPopupsReadStateAsync(bool checkInbox = true)
    {
        if (_chatPopups.Count == 0 || !_auth.IsAuthenticated) return;

        var rooms = await FetchChatRoomsAsync();
        if (rooms.Count > 0) SyncRoomsSnapshot(rooms);

        if (!checkInbox || _chatPopups.Count == 0) return;

        var inbox = await _auth.GetResultAsync<InboxListResultDto>("/api/notifications/v1/inbox?type=chat&page=1&pageSize=30&summary=false");
        if (!inbox.IsOk || inbox.Value?.Items is null) return;

        var byRoom = new Dictionary<Guid, List<InboxItemRowDto>>();
        foreach (var row in inbox.Value.Items)
        {
            if (TryExtractChatRoomId(row.TargetUrl) is not { } rid) continue;
            if (!byRoom.TryGetValue(rid, out var list)) byRoom[rid] = list = [];
            list.Add(row);
        }

        foreach (var p in _chatPopups.ToList())
        {
            var mentionOrEmergencyOnly = p.NotificationRequestIds.Count > 0 && p.Messages.All(m => m.IsMention || m.IsEmergency);
            var rows = byRoom.GetValueOrDefault(p.RoomId) ?? [];
            if (rows.Any(r => !r.IsRead && (!mentionOrEmergencyOnly || p.NotificationRequestIds.Contains(r.Id)))) continue;
            // A row is evidence only when it is this popup's own, or at least as new as its newest message.
            var newest = p.LastActivityAt.ToUniversalTime().AddSeconds(-1);
            if ((mentionOrEmergencyOnly || rows.Any(r => p.NotificationRequestIds.Contains(r.Id) || r.At.ToUniversalTime() >= newest))
                && !HoldForDraft(p))
                DismissChatPopup(p.RoomId);
        }
    }

    /// The first page of both room tabs, straight from the server.
    private async Task<List<RoomListDto>> FetchChatRoomsAsync()
    {
        var directTask = _auth.GetResultAsync<PagedResult<RoomListDto>>("/api/chat/rooms?tab=direct&page=1&pageSize=50");
        var groupTask = _auth.GetResultAsync<PagedResult<RoomListDto>>("/api/chat/rooms?tab=groups&page=1&pageSize=50");
        await Task.WhenAll(directTask, groupTask);

        var rooms = new List<RoomListDto>();
        if (directTask.Result is { IsOk: true, Value.Items: { } dItems }) rooms.AddRange(dItems);
        if (groupTask.Result is { IsOk: true, Value.Items: { } gItems }) rooms.AddRange(gItems);
        return rooms;
    }

    private void DismissCurrentlyViewedRooms(string? currentPath)
    {
        if (_chatPopups.Count == 0) return;
        var activeRoomId = _getActiveRoomId?.Invoke();
        var changed = false;
        for (var i = _chatPopups.Count - 1; i >= 0; i--)
        {
            if (IsViewingChatRoom(_chatPopups[i].RoomId, currentPath, activeRoomId, IsTabFocused))
            {
                RemoveChatPopupAt(i);
                changed = true;
            }
        }
        if (changed) OnChatPopupsMutated();
    }

    private void DismissNotificationBackedChatPopups()
    {
        if (_chatPopups.Count == 0) return;
        var changed = false;
        for (var i = _chatPopups.Count - 1; i >= 0; i--)
        {
            if (_chatPopups[i].NotificationRequestIds.Count > 0 && !HoldForDraft(_chatPopups[i]))
            {
                RemoveChatPopupAt(i);
                changed = true;
            }
        }
        if (changed) OnChatPopupsMutated();
    }

    private void RemoveChatPopupAt(int index)
    {
        if (index == 0) IsChatPopupReplyActive = false; // the card being replied to is gone
        if (_chatPopups[index].RoomId == _chatDraftRoomId) _chatDraftRoomId = null;
        BumpRoomClearVersion(_chatPopups[index].RoomId);
        _chatPopups.RemoveAt(index);
    }

    private void OnChatPopupsMutated()
    {
        if (_chatPopups.Count == 0)
        {
            ResetChatPopupInteractionState();
            CancelChatPopupTimer();
        }
        else
        {
            if (_chatPopups.Count <= 1) IsChatPopupOthersExpanded = false;
            RestartChatPopupTimer();
        }
        ChatPopupsChanged?.Invoke();
    }

    private void MarkRecentChatReadByRoom(Guid roomId)
    {
        var changed = false;
        var dec = 0;
        for (var i = 0; i < _recentNotifications.Count; i++)
        {
            var n = _recentNotifications[i];
            if (n.IsRead || TryExtractChatRoomId(n.TargetUrl) != roomId) continue;
            _recentNotifications[i] = n with { IsRead = true };
            changed = true;
            dec++;
        }
        if (!changed) return;
        SetUnread(Math.Max(0, UnreadCount - dec));
        NotificationsChanged?.Invoke();
    }

    private void ResetChatPopupInteractionState()
    {
        IsChatPopupHovered = false;
        IsChatPopupReplyActive = false;
        IsChatPopupOthersExpanded = false;
        _chatDraftRoomId = null;
        ChatPopupRemainingMs = ChatPopupAutoHideDuration.TotalMilliseconds;
    }

    private void ResetChatPopupsOnSignOut()
    {
        _chatSessionGen++;
        _snoozedChatRooms.Clear();
        _mutedArrivals.Clear();
        _roomClearVersion.Clear();
        CancelChatReconcile();
        DismissAllChatPopups();
    }

    private void CancelChatReconcile()
    {
        var cts = _chatReconcileCts;
        _chatReconcileCts = null;
        if (cts is null) return;
        try { cts.Cancel(); cts.Dispose(); } catch { }
    }

    private void DisposeChatPopups()
    {
        CancelChatPopupTimer();
        CancelChatReconcile();
    }

    private static async Task<string> ReadChatReplyErrorAsync(HttpResponseMessage res)
    {
        try
        {
            var err = await res.Content.ReadFromJsonAsync<ChatReplyErrorDto>();
            return err?.Code switch
            {
                "rate_limited" => "You're sending too fast. Wait a moment.",
                "content_too_long" => "Message is too long (max 4,000 characters).",
                "forbidden" => "You don't have permission to reply in this chat.",
                _ => string.IsNullOrWhiteSpace(err?.Message) ? "Couldn't send the reply. Try again." : err.Message!
            };
        }
        catch
        {
            return "Couldn't send the reply. Try again.";
        }
    }

    private sealed record ChatReplyErrorDto(string? Code, string? Message);
}
