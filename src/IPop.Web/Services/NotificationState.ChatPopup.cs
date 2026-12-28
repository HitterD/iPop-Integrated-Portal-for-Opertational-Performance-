using IPop.Application.Chat;
using IPop.Application.Notifications;

namespace IPop.Web.Services;

/// <summary>
/// Bottom-right chat popup stack state: visibility gates (focused open room + Notifier presence),
/// unread non-self message curation, single-card + summary-bar stacking, and 8s auto-hide timer.
/// </summary>
public partial class NotificationState
{
    internal static readonly TimeSpan ChatPopupAutoHideDuration = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan NotifierProbeWaitTimeout = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan UnmuteCatchUpWindow = TimeSpan.FromSeconds(5);

    private readonly List<ChatPopupRoom> _chatPopups = [];
    private readonly Dictionary<Guid, int> _roomClearVersion = [];
    /// Popups hidden in this tab. ServerMuted: the server has the mute too, the entry only waits for the room list to show it.
    private readonly Dictionary<Guid, (DateTimeOffset Until, bool ServerMuted)> _snoozedChatRooms = [];
    /// Last message per room kept quiet as muted: an unmute on another device can still be on its way
    /// to this tab's room list (chatRoomsChanged, then a debounced reload).
    private readonly Dictionary<Guid, (IncomingChatMessage Message, DateTimeOffset At)> _mutedArrivals = [];
    private Guid? _chatDraftRoomId;
    private Func<Guid?>? _getActiveRoomId;
    private Func<string>? _getCurrentPath;
    private Func<Guid, RoomListDto?>? _getRoomById;
    private CancellationTokenSource? _chatPopupTimerCts;
    private DateTimeOffset _chatPopupLastTickUtc;
    private int _chatSessionGen;

    public IReadOnlyList<ChatPopupRoom> ChatPopups => _chatPopups;
    public ChatPopupRoom? ActiveChatPopup => _chatPopups.Count > 0 ? _chatPopups[0] : null;
    public IReadOnlyList<ChatPopupRoom> OtherChatPopups => _chatPopups.Count > 1 ? _chatPopups.GetRange(1, _chatPopups.Count - 1) : [];
    public int OtherChatUnreadTotal => _chatPopups.Skip(1).Sum(r => Math.Max(r.TotalUnreadCount, r.Messages.Count));

    public bool IsTabFocused { get; private set; } = true;
    public bool IsChatPopupHovered { get; private set; }
    public bool IsChatPopupReplyActive { get; private set; }
    public bool IsChatPopupOthersExpanded { get; private set; }
    /// Hidden under an open sheet or dialog (phones, notif-toast.css).
    public bool IsChatPopupCovered { get; private set; }
    public bool IsChatPopupPaused => IsChatPopupHovered || IsChatPopupReplyActive || IsChatPopupOthersExpanded || IsChatPopupCovered;
    public double ChatPopupRemainingMs { get; private set; } = ChatPopupAutoHideDuration.TotalMilliseconds;
    public double ChatPopupProgress => Math.Clamp(ChatPopupRemainingMs / ChatPopupAutoHideDuration.TotalMilliseconds, 0d, 1d);

    public event Action? ChatPopupsChanged;
    public event Action? ChatPopupTimerTick;

    internal Task PendingChatPopup { get; private set; } = Task.CompletedTask;
    internal Task PendingChatHydrate { get; private set; } = Task.CompletedTask;
    internal Task PendingUnmuteRecheck { get; private set; } = Task.CompletedTask;

    public void BindChatContext(Func<Guid?> getActiveRoomId, Func<string> getCurrentPath, Func<Guid, RoomListDto?> getRoomById)
    {
        _getActiveRoomId = getActiveRoomId;
        _getCurrentPath = getCurrentPath;
        _getRoomById = getRoomById;
    }

    public void UnbindChatContext()
    {
        _getActiveRoomId = null;
        _getCurrentPath = null;
        _getRoomById = null;
    }

    public void SetTabFocused(bool focused)
    {
        if (IsTabFocused == focused) return;
        IsTabFocused = focused;
        if (focused) DismissCurrentlyViewedRooms(_getCurrentPath?.Invoke());
    }

    public void OnLocationChanged(string currentPath)
    {
        if (IsTabFocused) DismissCurrentlyViewedRooms(currentPath);
    }

    public void SyncRoomsSnapshot(IEnumerable<RoomListDto> rooms)
    {
        var list = rooms.ToList();
        // Once the list shows the server mute it alone decides, so unmuting in Chat brings popups back.
        foreach (var room in list)
            if (room.IsMuted && _snoozedChatRooms.TryGetValue(room.Id, out var snooze) && snooze.ServerMuted)
                _snoozedChatRooms.Remove(room.Id);

        ApplyRoomsToChatPopups(list);
        // Last, with nothing after it: a card raised here must not be judged by the snapshot that released it.
        ReleaseMutedArrivals(list);
    }

    private void ApplyRoomsToChatPopups(List<RoomListDto> list)
    {
        if (_chatPopups.Count == 0) return;
        var changed = false;
        foreach (var room in list)
        {
            var idx = _chatPopups.FindIndex(p => p.RoomId == room.Id);
            if (idx < 0) continue;

            var popup = _chatPopups[idx];
            if (room.UnreadCount <= 0)
            {
                // Thread mentions never count as room unread: their read state comes from the inbox.
                if (!popup.SawRoomUnread && popup.NotificationRequestIds.Count > 0) continue;
                if (HoldForDraft(popup)) continue;
                RemoveChatPopupAt(idx);
                changed = true;
                continue;
            }

            popup.SawRoomUnread = true;
            // The client list can be stale-high (read on another device), so it only ever lowers the count;
            // new messages raise it themselves and hydration takes the server's number.
            if (room.UnreadCount >= popup.TotalUnreadCount) continue;
            popup.TotalUnreadCount = room.UnreadCount;
            if (popup.Messages.Count > room.UnreadCount)
                popup.Messages.RemoveRange(0, popup.Messages.Count - room.UnreadCount);
            changed = true;
        }
        if (changed) OnChatPopupsMutated();
    }

    private void ReleaseMutedArrivals(List<RoomListDto> list)
    {
        foreach (var room in list)
        {
            if (room.IsMuted || !_mutedArrivals.Remove(room.Id, out var held) || _time.GetUtcNow() - held.At > UnmuteCatchUpWindow)
                continue;
            if (room.UnreadCount > 0) ReplayMutedArrival(held.Message, room);
            else PendingUnmuteRecheck = RecheckMutedArrivalAsync(held.Message, _chatSessionGen);
        }
    }

    private void ReplayMutedArrival(IncomingChatMessage m, RoomListDto room)
        => HandleIncomingChatMessage(m with { Room = room, RoomMuted = false }, _getCurrentPath?.Invoke() ?? "");

    /// "Unread 0" can be the answer of a reload sent before the message was stored: ask once more.
    private async Task RecheckMutedArrivalAsync(IncomingChatMessage m, int sessionGen)
    {
        var room = (await FetchChatRoomsAsync(m.Message.RoomId)).FirstOrDefault(r => r.Id == m.Message.RoomId);
        if (sessionGen == _chatSessionGen && room is { IsMuted: false, UnreadCount: > 0 }) ReplayMutedArrival(m, room);
    }

    public void SetChatPopupHovered(bool hovered)
    {
        if (IsChatPopupHovered == hovered) return;
        FlushChatPopupElapsed();
        IsChatPopupHovered = hovered;
        ChatPopupTimerTick?.Invoke();
    }

    /// Nobody can see a covered card, so its 8 s wait (an emergency must not run out unseen).
    public void SetChatPopupCovered(bool covered)
    {
        if (IsChatPopupCovered == covered) return;
        FlushChatPopupElapsed();
        IsChatPopupCovered = covered;
        ChatPopupTimerTick?.Invoke();
    }

    public void SetChatPopupReplyActive(bool active)
    {
        if (IsChatPopupReplyActive == active) return;
        FlushChatPopupElapsed();
        IsChatPopupReplyActive = active;
        if (!active) EndChatPopupReply();
        ChatPopupTimerTick?.Invoke();
    }

    /// The reply box of this room holds unsent text (or no longer does).
    public void SetChatPopupDraft(Guid roomId, bool hasText) => _chatDraftRoomId = hasText ? roomId : null;

    /// Read on another device while a reply is half typed: the card (and the text) stays.
    private bool HoldForDraft(ChatPopupRoom popup)
    {
        if (popup.RoomId != _chatDraftRoomId) return false;
        popup.ReadElsewhere = true;
        return true;
    }

    private void EndChatPopupReply()
    {
        _chatDraftRoomId = null;
        foreach (var p in _chatPopups.Where(p => p.ReadElsewhere).ToList()) DismissChatPopup(p.RoomId);
    }

    public void SetChatPopupOthersExpanded(bool expanded)
    {
        if (IsChatPopupOthersExpanded == expanded) return;
        FlushChatPopupElapsed();
        IsChatPopupOthersExpanded = expanded;
        ChatPopupTimerTick?.Invoke();
    }

    internal void HandleIncomingChatMessage(IncomingChatMessage m, string currentPath)
    {
        if (PracticeHold is not null || m.Message.IsDeleted) return;
        if (ChatIdentity.IsOwn(m.Message, _auth.Me)) return;

        _notifier.RefreshIfStale();

        var roomId = m.Message.RoomId;
        var viewingOpen = IsViewingChatRoom(roomId, currentPath, _getActiveRoomId?.Invoke(), IsTabFocused, m.IsActiveRoom);
        if (m.RoomMuted || m.MentionsMe || m.Message.Type is "system" or "emergency" || viewingOpen)
        {
            if (viewingOpen && !m.RoomMuted && !m.MentionsMe && m.Message.Type is not ("system" or "emergency")
                && !ShouldSuppress(ChatMessageType, $"/chat/{roomId:D}") && !_auth.IsBusy)
            {
                PlaySound("ipopSound.play", "tick");
            }
            if (m.RoomMuted && !m.MentionsMe && m.Message.Type is not ("system" or "emergency"))
                _mutedArrivals[roomId] = (m, _time.GetUtcNow());
            return;
        }

        if (ShouldSuppress(ChatMessageType, $"/chat/{roomId:D}") || _auth.IsBusy || IsRoomSnoozed(roomId))
            return;

        // Important only: a group message waits in Chat (a mention comes as its own notification), a direct one shows
        // from a leader or VIP.
        var onlyImportant = Focus?.ImportantOnly == true;
        if (onlyImportant && m.Room is { Type: "group" }) return;

        if (_notifier.Settled)
        {
            if (_notifier.IsHere) return;
            if (!onlyImportant) { CommitChatMessagePopup(m); return; }
        }

        PendingChatPopup = CommitChatMessageLaterAsync(m, currentPath, onlyImportant, _chatSessionGen, GetRoomClearVersion(roomId));
    }

    private async Task CommitChatMessageLaterAsync(IncomingChatMessage m, string currentPath, bool onlyImportant, int sessionGen, int clearVer)
    {
        if (onlyImportant && !await PassesFocusAsync(m.Message.SenderId)) return;
        var here = await _notifier.IsHereAfterFirstAnswerAsync(NotifierProbeWaitTimeout);
        if (here || sessionGen != _chatSessionGen || clearVer != GetRoomClearVersion(m.Message.RoomId)) return;

        var path = _getCurrentPath?.Invoke() ?? currentPath;
        if (IsViewingChatRoom(m.Message.RoomId, path, _getActiveRoomId?.Invoke(), IsTabFocused, m.IsActiveRoom)) return;
        if (ShouldSuppress(ChatMessageType, $"/chat/{m.Message.RoomId:D}") || _auth.IsBusy || IsRoomSnoozed(m.Message.RoomId)) return;

        CommitChatMessagePopup(m);
    }

    private void CommitChatMessagePopup(IncomingChatMessage m)
    {
        var msg = m.Message;
        var isGroup = m.Room is { Type: "group" };
        // A group's name is typed by people: it can hold a password too.
        var roomName = PasscodeMask.Title(isGroup
            ? (string.IsNullOrWhiteSpace(m.Room!.Name) ? "Group" : m.Room.Name!)
            : (m.Room?.RecipientName ?? msg.SenderName));

        var popupMsg = new ChatPopupMessage(
            msg.Id,
            string.IsNullOrWhiteSpace(msg.SenderName) ? roomName : msg.SenderName,
            Focus?.HideContent == true ? "New message" : FormatChatPopupPreview(msg),
            msg.CreatedAt.Kind == DateTimeKind.Utc ? msg.CreatedAt.ToLocalTime() : msg.CreatedAt);

        UpsertPopupRoom(msg.RoomId, roomName, isGroup, $"/chat/{msg.RoomId:D}", popupMsg,
            isMention: false, isEmergency: false, requestId: null, roomHint: m.Room);

        var now = _time.GetUtcNow().UtcDateTime;
        if (now - _lastChatSound > TimeSpan.FromSeconds(3))
        {
            _lastChatSound = now;
            PlaySound("ipopSound.playFor", isGroup ? "group" : "dm", false);
        }
    }

    internal void HandleIncomingChatDelivery(NotificationDeliveryState delivery, Guid roomId)
    {
        if (delivery.ActorId is { } actorId && _auth.Me?.UserId == actorId) return;

        var currentPath = _getCurrentPath?.Invoke() ?? "";
        var emergency = IsEmergency(delivery.EventType);
        if (IsViewingChatRoom(roomId, currentPath, _getActiveRoomId?.Invoke(), IsTabFocused))
        {
            if (!ShouldSuppress(delivery.EventType ?? "chat", delivery.TargetUrl, delivery.Priority) && (!_auth.IsBusy || emergency))
                PlaySound("ipopSound.play", "tick");
            return;
        }

        if (ShouldSuppress(delivery.EventType ?? "chat", delivery.TargetUrl, delivery.Priority) || (_auth.IsBusy && !emergency))
            return;
        if (!emergency && IsRoomSnoozed(roomId))
            return;

        if (_notifier.Settled)
        {
            if (_notifier.IsHere) return;
            CommitChatDeliveryPopup(delivery, roomId);
            return;
        }

        PendingChatPopup = CommitChatDeliveryAfterProbeAsync(delivery, roomId, _chatSessionGen, GetRoomClearVersion(roomId));
    }

    private async Task CommitChatDeliveryAfterProbeAsync(NotificationDeliveryState delivery, Guid roomId, int sessionGen, int clearVer)
    {
        var here = await _notifier.IsHereAfterFirstAnswerAsync(NotifierProbeWaitTimeout);
        if (here || sessionGen != _chatSessionGen || clearVer != GetRoomClearVersion(roomId)) return;

        var emergency = IsEmergency(delivery.EventType);
        if (IsViewingChatRoom(roomId, _getCurrentPath?.Invoke() ?? "", _getActiveRoomId?.Invoke(), IsTabFocused)) return;
        if (ShouldSuppress(delivery.EventType ?? "chat", delivery.TargetUrl, delivery.Priority) || (_auth.IsBusy && !emergency)) return;
        if (!emergency && IsRoomSnoozed(roomId)) return;

        CommitChatDeliveryPopup(delivery, roomId);
    }

    private void CommitChatDeliveryPopup(NotificationDeliveryState delivery, Guid roomId)
    {
        var room = _getRoomById?.Invoke(roomId);
        var isGroup = room is { Type: "group" };
        var fallbackRoomName = ExtractRoomNameFromTitle(delivery.Title);
        var roomName = PasscodeMask.Title(room is null
            ? fallbackRoomName
            : (isGroup ? (string.IsNullOrWhiteSpace(room.Name) ? "Group" : room.Name!) : (room.RecipientName ?? fallbackRoomName)));

        var (sender, text) = ParseDeliverySenderAndText(delivery.Body, isGroup ? "Message" : roomName);
        var jumpId = TryExtractJumpMessageId(delivery.TargetUrl);
        var isMention = (delivery.EventType ?? "").Contains("mention", StringComparison.OrdinalIgnoreCase);
        var isEmergency = IsEmergency(delivery.EventType);
        var atLocal = delivery.DeliveredAt is { } dt
            ? (dt.Kind == DateTimeKind.Utc ? dt.ToLocalTime() : dt)
            : DateTime.Now;

        var popupMsg = new ChatPopupMessage(
            jumpId ?? delivery.RequestId,
            sender,
            delivery.HideContent && !isEmergency ? "New message" : text,
            atLocal,
            IsMention: isMention,
            IsEmergency: isEmergency,
            IsSynthetic: jumpId is null);

        UpsertPopupRoom(roomId, roomName, isGroup, delivery.TargetUrl ?? $"/chat/{roomId:D}", popupMsg,
            isMention: isMention, isEmergency: isEmergency, requestId: delivery.RequestId, roomHint: room);

        var (module, urgent) = SoundFor(delivery.EventType, delivery.Priority);
        PlaySound("ipopSound.playFor", module, urgent);
    }

    private void UpsertPopupRoom(
        Guid roomId,
        string roomName,
        bool isGroup,
        string targetUrl,
        ChatPopupMessage msg,
        bool isMention,
        bool isEmergency,
        Guid? requestId,
        RoomListDto? roomHint)
    {
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        var replyingElsewhere = IsChatPopupReplyActive && ActiveChatPopup is { } front && front.RoomId != roomId;
        var existingIdx = _chatPopups.FindIndex(p => p.RoomId == roomId);
        ChatPopupRoom popup;
        if (existingIdx >= 0)
        {
            popup = _chatPopups[existingIdx];
            _chatPopups.RemoveAt(existingIdx);
            popup.RoomName = roomName;
            popup.IsGroup = isGroup || popup.IsGroup;
            popup.TargetUrl = targetUrl;
            popup.LastActivityAt = msg.At;
            popup.LastActivityUtc = nowUtc;
        }
        else
        {
            popup = new ChatPopupRoom(roomId, roomName, isGroup, targetUrl, msg.At, nowUtc);
        }

        popup.ReadElsewhere = false;
        if (isMention) popup.HasMention = true;
        if (isEmergency) popup.IsEmergency = true;

        var isNewMessage = true;
        var msgIdx = popup.Messages.FindIndex(x => x.Id == msg.Id);
        if (msgIdx >= 0)
        {
            popup.Messages[msgIdx] = msg;
            isNewMessage = false;
        }
        else
        {
            popup.Messages.Add(msg);
        }

        if (requestId is { } rid)
        {
            popup.LatestNotificationRequestId = rid;
            popup.NotificationRequestIds.Add(rid);
        }

        var hintedUnread = roomHint?.UnreadCount ?? _getRoomById?.Invoke(roomId)?.UnreadCount ?? 0;
        popup.TotalUnreadCount = Math.Max(popup.TotalUnreadCount + (isNewMessage ? 1 : 0), popup.Messages.Count);
        if (hintedUnread > 0) popup.SawRoomUnread = true;

        _chatPopups.Insert(replyingElsewhere ? 1 : 0, popup);
        RestartChatPopupTimer();
        ChatPopupsChanged?.Invoke();

        // A new card asks the server what is really unread (older unread messages, or none of the stale ones).
        if (_auth.IsAuthenticated && (existingIdx < 0 || popup.TotalUnreadCount > popup.Messages.Count || msg.IsSynthetic))
        {
            PendingChatHydrate = HydrateUnreadMessagesAsync(roomId, popup.TotalUnreadCount);
        }
    }

    internal async Task HydrateUnreadMessagesAsync(Guid roomId, int expectedUnread)
    {
        if (!_auth.IsAuthenticated) return;
        var clearVer = GetRoomClearVersion(roomId);
        var serverUnread = (await FetchChatRoomsAsync(roomId)).FirstOrDefault(r => r.Id == roomId)?.UnreadCount;
        // Nothing unread at top level (a thread mention): keep the notification's own text.
        if (serverUnread is 0 || clearVer != GetRoomClearVersion(roomId)) return;
        var res = await _auth.GetResultAsync<PagedResult<MessageDto>>($"/api/chat/rooms/{roomId:D}/messages?page=1&pageSize=15");
        if (!res.IsOk || res.Value?.Items is null) return;
        if (clearVer != GetRoomClearVersion(roomId)) return;

        var popup = _chatPopups.FirstOrDefault(p => p.RoomId == roomId);
        if (popup is null) return;

        var effectiveUnread = serverUnread ?? Math.Max(expectedUnread, popup.TotalUnreadCount);
        if (serverUnread > 0) popup.SawRoomUnread = true;
        var filtered = SelectUnreadOtherMessages(res.Value.Items, _auth.Me?.UserId, effectiveUnread);
        // A message deleted since it reached the card (or while it was held) must not keep its text there.
        popup.Messages.RemoveAll(m => res.Value.Items.Any(i => i.Id == m.Id && i.IsDeleted));
        if (filtered.Count == 0)
        {
            if (popup.Messages.Count == 0) DismissChatPopup(roomId);
            return;
        }

        var existingById = popup.Messages.Where(m => !m.IsSynthetic).ToDictionary(m => m.Id);
        popup.Messages.RemoveAll(m => m.IsSynthetic);

        foreach (var item in filtered)
        {
            var merged = existingById.TryGetValue(item.Id, out var prev)
                ? item with { IsMention = item.IsMention || prev.IsMention, IsEmergency = item.IsEmergency || prev.IsEmergency }
                : item;

            var idx = popup.Messages.FindIndex(m => m.Id == merged.Id);
            if (idx >= 0) popup.Messages[idx] = merged;
            else popup.Messages.Add(merged);
        }

        popup.Messages.Sort((a, b) => a.At.CompareTo(b.At));
        popup.TotalUnreadCount = Math.Max(effectiveUnread, popup.Messages.Count);
        ChatPopupsChanged?.Invoke();
    }

    private void RestartChatPopupTimer()
    {
        CancelChatPopupTimer();
        if (_chatPopups.Count == 0)
        {
            ChatPopupRemainingMs = ChatPopupAutoHideDuration.TotalMilliseconds;
            return;
        }
        ChatPopupRemainingMs = ChatPopupAutoHideDuration.TotalMilliseconds;
        _chatPopupLastTickUtc = _time.GetUtcNow();
        var cts = _chatPopupTimerCts = new CancellationTokenSource();
        _ = RunChatPopupTimerAsync(cts.Token);
    }

    private async Task RunChatPopupTimerAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _chatPopups.Count > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), _time, ct);
                if (ct.IsCancellationRequested || _chatPopups.Count == 0) break;
                if (FlushChatPopupElapsed()) break;
                if (!IsChatPopupCovered) ChatPopupTimerTick?.Invoke(); // nobody sees a covered card redraw
            }
        }
        catch (OperationCanceledException) { }
    }

    private bool FlushChatPopupElapsed()
    {
        var now = _time.GetUtcNow();
        var dt = (now - _chatPopupLastTickUtc).TotalMilliseconds;
        _chatPopupLastTickUtc = now;
        if (IsChatPopupPaused || dt <= 0 || _chatPopups.Count == 0) return false;
        ChatPopupRemainingMs = Math.Max(0d, ChatPopupRemainingMs - dt);
        if (ChatPopupRemainingMs > 0d) return false;
        DismissAllChatPopups();
        return true;
    }

    private void CancelChatPopupTimer()
    {
        var cts = _chatPopupTimerCts;
        _chatPopupTimerCts = null;
        if (cts is null) return;
        try { cts.Cancel(); cts.Dispose(); } catch { }
    }

    private bool IsRoomSnoozed(Guid roomId)
    {
        if (!_snoozedChatRooms.TryGetValue(roomId, out var snooze)) return false;
        if (_time.GetUtcNow() < snooze.Until) return true;
        _snoozedChatRooms.Remove(roomId);
        return false;
    }

    private int GetRoomClearVersion(Guid roomId)
        => _roomClearVersion.TryGetValue(roomId, out var ver) ? ver : 0;

    private void BumpRoomClearVersion(Guid roomId)
        => _roomClearVersion[roomId] = GetRoomClearVersion(roomId) + 1;
}
