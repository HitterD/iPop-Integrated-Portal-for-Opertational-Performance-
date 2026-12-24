// Chat page — message actions (context menu, reply, edit, forward, reactions, threads), drawer panels, DM/group creation, room administration.
//
// Part of the Chat partial class. The class was split by responsibility out of a single
// ~1,500-line @code block; members were moved verbatim, never renamed or re-scoped.
// _Imports.razor only reaches .razor files, so usings are restated in each part.
using System.Net.Http.Json;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Chat
{
    // ---- Context Menu (Task 13.1) ----

    private void ShowCtx(Guid msgId, Microsoft.AspNetCore.Components.Web.MouseEventArgs e)
    {
        lastEscapeTicks = 0; // A newly opened menu is a new layer, even after a rapid Escape.
        ctxMsgId = msgId;
        ctxX = e.ClientX;
        ctxY = e.ClientY;
        ctxNeedsPlacement = true;
        a11yKbdCtxFor = msgId;
        a11yFocusMenuPending = true;
        a11yAnchorPending = false;
    }

    private void CloseCtx()
    {
        roomMoreOpen = false;
        ctxMsgId = null;
        plusMenuOpen = false;
        pickerOpen = false;
        stickerOpen = false;
        reactPickerMsgId = null;
    }

    /// v6 placeholder: "Message {first name}" in a DM, "Message {group name}" in a group.
    private string ComposerPlaceholder
    {
        get
        {
            var name = GetActiveRoomName();
            if (ChatSvc.ActiveRoom?.Type == "dm")
                name = IPop.Application.PersonName.Short(name);
            return string.IsNullOrWhiteSpace(name) ? "Message" : $"Message {name}";
        }
    }

    // ---- Reply (Task 13.2) ----

    private void StartReply(Guid msgId)
    {
        ctxMsgId = null;
        _ = GuardDiscard(() => { EndEdit(); ReplyTo(msgId); return Task.CompletedTask; });
    }

    private void ReplyTo(Guid msgId)
    {
        replyToMsg = ChatSvc.ActiveMessages.FirstOrDefault(m => m.Id == msgId);
        ctxMsgId = null;
        // The click left focus on the Reply button (or on <body> once the menu closed);
        // put the caret back in the composer, on phones too — replying means typing.
        focusComposerPending = true;
        focusComposerOnTouch = true;
    }

    private void CancelReply()
    {
        replyToMsg = null;
        focusComposerPending = true;
    }

    // ---- Delete (Task 13.3; editing lives in Chat.Edit.cs) ----

    private async Task ConfirmDelete(Guid msgId)
    {
        ctxMsgId = null;
        await Auth.SendAsync(HttpMethod.Delete, $"/api/chat/rooms/{ChatSvc.ActiveRoomId}/messages/{msgId}");
    }

    // ---- Forward (Task 13.4) ----

    private void StartForward(Guid msgId)
    {
        forwardMsgId = msgId;
        forwardOperationKey = Guid.NewGuid();
        forwardOpen = true;
        ctxMsgId = null;
    }

    private async Task ForwardTo(Guid targetRoomId)
    {
        if (forwardMsgId is null || forwarding) return;
        forwarding = true;
        var operation = forwardOperationKey;
        try
        {
            using var res = await Auth.SendAsync(HttpMethod.Post,
                $"/api/chat/rooms/{ChatSvc.ActiveRoomId}/messages/{forwardMsgId}/forward",
                new { targetRoomId, idempotencyKey = forwardOperationKey });
            if (res.IsSuccessStatusCode)
                Toasts.Show("Message forwarded successfully.", ToastKind.Success);
            else
                Toasts.Show("Failed to forward message.", ToastKind.Error);
            // Not the dialog opened since for another message (the chat was switched while this one was on its way).
            if (forwardOperationKey == operation) { forwardOpen = false; forwardMsgId = null; }
        }
        finally { forwarding = false; }
    }

    private async Task OnPollCreated(string pollPayload)
    {
        pollModalOpen = false;
        if (ChatSvc.ActiveRoomId is not { } roomId) return;
        await ChatSvc.SendMessageAsync(pollPayload, null, "poll");
        if (ChatSvc.ActiveRoomId == roomId) scrollToBottom = true;
    }

    /// The browser is still asking for the microphone: another tap must not ask a second time.
    private bool voiceStarting;

    private async Task StartVoiceRecord()
    {
        if (voiceStarting || isRecordingVoice) return;
        voiceStarting = true;
        selfRef ??= DotNetObjectReference.Create(this);
        var roomId = ChatSvc.ActiveRoomId;
        bool ok;
        try { ok = await JS.InvokeAsync<bool>("ipop.startAudioRecord", selfRef); }
        finally { voiceStarting = false; }
        // The permission can be given after this page, or this chat, was left: nothing records then.
        if (_disposed || ChatSvc.ActiveRoomId != roomId)
        {
            if (ok) await JS.InvokeVoidAsync("ipop.cancelAudioRecord");
            return;
        }
        if (ok)
        {
            voiceRoomId = roomId;
            isRecordingVoice = true;
            MicroVoiceStarted();
            StateHasChanged();
        }
        else
        {
            Toasts.Show("Microphone permission is required to record audio.", ToastKind.Warning);
        }
    }

    private async Task StopAndSendVoiceRecord()
    {
        selfRef ??= DotNetObjectReference.Create(this);
        MicroVoiceStopped();
        // Sent from this moment: picking another chat while the recorder finishes must not throw it away.
        isRecordingVoice = false;
        await JS.InvokeVoidAsync("ipop.stopAudioRecord", selfRef);
        StateHasChanged();
    }

    private async Task CancelVoiceRecord()
    {
        MicroVoiceStopped();
        await JS.InvokeVoidAsync("ipop.cancelAudioRecord");
        isRecordingVoice = false;
        StateHasChanged();
    }

    /// The chat the recording was made in: that is where it goes, whatever is on screen when the upload ends.
    private Guid? voiceRoomId;

    [Microsoft.JSInterop.JSInvokable]
    public async Task OnVoiceRecorded(string base64Audio, long fileSize, long durationMs)
    {
        if (isRecordingVoice) MicroVoiceStopped(); // 2-minute limit stopped it from JS
        isRecordingVoice = false;
        await InvokeAsync(StateHasChanged);
        if (durationMs > 120000 || string.IsNullOrWhiteSpace(base64Audio) || voiceRoomId is not { } room) return;
        try
        {
            var bytes = Convert.FromBase64String(base64Audio);
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(room.ToString()), "roomId");
            var byteContent = new ByteArrayContent(bytes);
            byteContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/webm");
            form.Add(byteContent, "file", $"voice_{DateTime.UtcNow:yyyyMMdd_HHmmss}.webm");

            var res = await Auth.SendMultipartAsync($"/api/chat/attachments/upload?roomId={room}", form);
            var attachments = res.IsSuccessStatusCode ? await res.Content.ReadFromJsonAsync<List<IPop.Application.Chat.AttachmentDto>>() : null;
            if (attachments?.FirstOrDefault() is not { } att)
            {
                Toasts.Show("Couldn't send the voice message. Please record it again.", ToastKind.Error);
                return;
            }
            await ChatSvc.SendMessageAsync("(voice)", null, "text", [att.Id], [att], toRoom: room);
            if (ChatSvc.ActiveRoomId == room) scrollToBottom = true;
        }
        catch (Exception ex)
        {
            Toasts.Show("Failed to send voice message: " + ex.Message, ToastKind.Error);
        }
    }

    // ---- Reactions (Task 13.5) ----

    private async Task QuickReact(Guid msgId, string emoji)
    {
        ctxMsgId = null;
        if (ChatSvc.IsPending(msgId) || ChatSvc.IsFailed(msgId)) return; // not on the server yet
        // Flip the pill immediately, then let the hub's reactionChanged settle the count.
        // Reloading page 1 here used to discard older pages and the scroll position.
        ChatSvc.ToggleReactionLocal(msgId, emoji);
        var res = await Auth.SendAsync(HttpMethod.Post, $"/api/chat/messages/{msgId}/reactions", new { emoji });
        if (!res.IsSuccessStatusCode) ChatSvc.ToggleReactionLocal(msgId, emoji); // undo
    }

    // ---- Thread (Task 13.6) ----

    // ipop-37: dedup set for live thread replies, keyed by IdempotencyKey — the hub
    // re-broadcasts every send to all group members including the sender's optimistic
    // echo, so without this a sender sees their own reply twice. Scoped to the
    // currently-expanded thread: cleared on every ToggleThread transition (ipop-37b),
    // since keys left behind would drop legitimate pushes after a collapse/expand cycle.
    private readonly HashSet<Guid> threadReplySeenKeys = [];

    /// ipop-37: hub 'threadReply' events land here. Only append while that exact thread
    /// is expanded; dedup by IdempotencyKey covers both own-sends echoed back and races.
    private void OnThreadReplyReceived(IPop.Application.Chat.MessageDto reply) => _ = InvokeAsync(() =>
    {
        if (!threadReplySeenKeys.Add(reply.IdempotencyKey)) return;
        if (expandedThreadId != reply.ThreadParentId) return;
        threadReplies.Add(reply);
        // ipop-48: a live reply grows the list without the server total moving, which would
        // make HasMoreThreadReplies read as "nothing more" one reply too early. Keep them in step.
        threadTotal++;
        StateHasChanged();
    });

    private async Task ToggleThread(Guid parentId)
    {
        if (expandedThreadId == parentId)
        {
            expandedThreadId = null;
            threadReplies = [];
            threadTotal = 0;
            threadPage = 1;
            // ipop-37b: scope the dedup set to the currently-expanded thread. Leaving
            // keys behind would drop legitimate live pushes after a collapse/expand
            // cycle (re-arming the original bug) and grow unbounded on a long-lived page.
            threadReplySeenKeys.Clear();
            return;
        }
        expandedThreadId = parentId;
        var result = await Auth.GetAsync<IPop.Application.Chat.PagedResult<IPop.Application.Chat.MessageDto>>($"/api/chat/messages/{parentId}/thread?pageSize=50");
        // ipop-37c: superseded-request guard — a room switch or collapse during the fetch
        // must not resurrect stale thread state (a hub push in that window lands in the
        // OLD list and gets cleared; without this check its reassign would undo the reset).
        if (expandedThreadId != parentId)
            return;
        threadReplySeenKeys.Clear();
        threadReplies = result?.Items.ToList() ?? [];
        threadTotal = result?.TotalCount ?? 0;
        threadPage = 1;
        // Re-seed the dedup set with what we just fetched so the next live push for
        // these replies is not double-appended (server acks may not have arrived yet).
        foreach (var r in threadReplies)
            threadReplySeenKeys.Add(r.IdempotencyKey);
    }

    /// ipop-48: fetch the next page of thread replies. Dedup goes through the SAME
    /// threadReplySeenKeys set the live-push path uses — a reply that arrived over the hub
    /// while page 1 was on screen is also on page 2 from the server, and must not double up.
    private async Task LoadMoreThreadReplies()
    {
        if (expandedThreadId is not { } parentId || threadLoadingMore) return;
        threadLoadingMore = true;
        try
        {
            var next = threadPage + 1;
            var result = await Auth.GetAsync<IPop.Application.Chat.PagedResult<IPop.Application.Chat.MessageDto>>($"/api/chat/messages/{parentId}/thread?page={next}&pageSize=50");
            // Same superseded-request guard as the initial load: a collapse or a switch to
            // another thread mid-fetch must not graft these replies onto the wrong thread.
            if (expandedThreadId != parentId) return;
            threadPage = next;
            if (result is null) return;
            // A live push already counted itself into threadTotal; the server's figure is
            // authoritative for what remains, so take the larger of the two rather than
            // letting either one strand the load-more row.
            threadTotal = Math.Max(threadTotal, result.TotalCount);
            foreach (var r in result.Items)
                if (threadReplySeenKeys.Add(r.IdempotencyKey))
                    threadReplies.Add(r);
        }
        finally
        {
            threadLoadingMore = false;
        }
    }

    // ---- Group Info (Task 15.1) ----

    private bool leaveConfirmOpen;
    private string leaveConfirmMessage = "";

    private void LeaveGroup()
    {
        if (ChatSvc.ActiveRoomId is null || ChatSvc.ActiveRoom is null) return;
        var role = ChatSvc.ActiveRoom.CurrentUserRole;
        var others = ChatSvc.ActiveRoom.Members.Where(m => m.UserId != GetCurrentUserId()).ToList();
        if (role == "owner" && others.Count > 0)
        {
            var next = others.OrderBy(m => m.Role == "admin" ? 0 : 1).First();
            leaveConfirmMessage = $"You are the group owner. Ownership will transfer to {next.Name}. Leave {ChatSvc.ActiveRoom.Name}?";
        }
        else if (role == "owner" && others.Count == 0)
            leaveConfirmMessage = $"You are the last member. The group will be archived. Leave {ChatSvc.ActiveRoom.Name}?";
        else
            leaveConfirmMessage = $"Leave {ChatSvc.ActiveRoom.Name}? This conversation will be removed from your list.";
        leaveConfirmOpen = true;
    }

    private async Task ConfirmLeaveGroup()
    {
        leaveConfirmOpen = false;
        var roomId = ChatSvc.ActiveRoomId;
        await Auth.SendAsync(HttpMethod.Delete, $"/api/chat/rooms/{roomId}/leave");
        if (ChatSvc.ActiveRoomId == roomId) CloseDetail();
        await ChatSvc.LoadRoomsAsync();
    }

    // ---- Pinned Panel (Task 15.2) ----

    private async Task TogglePinPanel()
    {
        ToggleDrawerTab(ChatDrawerTab.Pinned);
    }

    /// ipop-34: hub 'pinnedChanged' events now land here. Always refresh the list so
    /// the sticky pinned bar stays live; the drawer tab reads the same cached list.
    /// ChatState has already merged the event's "X pinned/unpinned a message" row.
    private void OnPinnedChanged() => _ = InvokeAsync(async () =>
    {
        if (ChatSvc.ActiveRoomId is null) return;
        await LoadPinnedMessagesAsync();
    });

    // ---- Search (Task 15.3) ----

    private async Task DoSearch()
    {
        if (searchQuery.Length < 2 || ChatSvc.ActiveRoomId is not { } roomId) { searchResults = []; return; }
        var query = searchQuery;
        var result = await Auth.GetAsync<IPop.Application.Chat.PagedResult<IPop.Application.Chat.MessageDto>>($"/api/chat/rooms/{roomId}/search?q={Uri.EscapeDataString(query)}&pageSize=20");
        if (ChatSvc.ActiveRoomId != roomId || searchQuery != query) return;   // another chat, or newer text
        searchResults = result?.Items.ToList() ?? [];
    }

    /// Messages sent with files only carry the "(attachment)" placeholder as content —
    /// the attachment tiles say everything, so the placeholder is hidden.
    private static bool IsAttachmentPlaceholder(IPop.Application.Chat.MessageDto m) =>
        m.Attachments.Count > 0 &&
        (string.IsNullOrWhiteSpace(m.Content) || m.Content.Trim() == "(attachment)");

    // ---- Emergency Broadcast (Task 18.1) ----

    private async Task SendEmergency()
    {
        if (string.IsNullOrWhiteSpace(emergencyContent) || ChatSvc.ActiveRoomId is null) return;
        var roomId = ChatSvc.ActiveRoomId;
        await Auth.SendAsync(HttpMethod.Post, $"/api/chat/rooms/{roomId}/emergency", new { content = emergencyContent.Trim() });
        if (ChatSvc.ActiveRoomId != roomId) return;
        emergencyContent = "";
        emergencyConfirmOpen = false;
    }

    // ---- New DM / group creation (driven by the New chat panel) ----

    private async Task CreateDmWith(UserSearchResult user, (int Ticket, string Url)? asked = null)
    {
        var pick = asked ?? NewPick();
        var response = await Auth.SendAsync(HttpMethod.Post, "/api/chat/rooms/dm", new { recipientId = user.Id });
        if (response.IsSuccessStatusCode)
        {
            var room = await response.Content.ReadFromJsonAsync<IPop.Application.Chat.ChatRoomDto>();
            if (room is not null)
            {
                newChatOpen = false;
                await ChatSvc.LoadRoomsAsync();
                if (roomFilter == RoomFilter.Groups) roomFilter = RoomFilter.All;
                if (StillWanted(pick)) OpenRoom(room.Id);
                return;
            }
        }
        Toasts.Show("Could not start the conversation.", ToastKind.Error);
    }

    /// Creates the room, uploads the optional photo, then opens it. False keeps the panel
    /// open so the user can retry.
    private async Task<bool> CreateGroupWith(string name, IReadOnlyList<UserSearchResult> members,
        byte[]? photo = null, string? photoType = null, string? photoName = null)
    {
        var pick = NewPick();
        var response = await Auth.SendAsync(HttpMethod.Post, "/api/chat/rooms/group", new
        {
            name,
            memberIds = members.Select(m => m.Id).ToArray()
        });
        if (!response.IsSuccessStatusCode)
        {
            var code = await ErrorCodeAsync(response);
            Toasts.Show(code switch
            {
                "group_too_small" => "A group needs at least 2 other members.",
                "group_full" => "That is more members than a group can hold.",
                _ => "Could not create the group.",
            }, ToastKind.Error);
            return false;
        }
        var room = await response.Content.ReadFromJsonAsync<IPop.Application.Chat.ChatRoomDto>();
        if (room is null) { Toasts.Show("Could not create the group.", ToastKind.Error); return false; }

        if (photo is { Length: > 0 })
        {
            try
            {
                var content = new MultipartFormDataContent();
                var part = new ByteArrayContent(photo);
                part.Headers.ContentType = new(photoType ?? "image/jpeg");
                content.Add(part, "file", photoName ?? "group.jpg");
                var up = await Auth.SendMultipartAsync($"/api/chat/rooms/{room.Id}/avatar", content);
                if (!up.IsSuccessStatusCode)
                    Toasts.Show("Group created, but the photo could not be uploaded.", ToastKind.Warning);
            }
            catch { Toasts.Show("Group created, but the photo could not be uploaded.", ToastKind.Warning); }
        }

        newChatOpen = false;
        await ChatSvc.LoadRoomsAsync();
        if (roomFilter == RoomFilter.Unread) roomFilter = RoomFilter.All;
        if (StillWanted(pick)) OpenRoom(room.Id);
        return true;
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage res)
    {
        try
        {
            var b = await res.Content.ReadFromJsonAsync<Dictionary<string, object>>();
            return b?.GetValueOrDefault("code")?.ToString();
        }
        catch { return null; }
    }

    // ---- Add Member to Group (Fix 4) ----

    private async Task SearchAddMember()
    {
        if (addMemberQuery.Length < 2) { addMemberResults = []; return; }
        var query = addMemberQuery;
        var results = await Auth.GetAsync<List<UserSearchResult>>($"/api/chat/users/search?q={Uri.EscapeDataString(query)}");
        if (addMemberQuery != query) return;
        addMemberResults = results ?? [];
    }

    private async Task AddMemberToGroup(UserSearchResult user)
    {
        if (ChatSvc.ActiveRoomId is null) return;
        var roomId = ChatSvc.ActiveRoomId;
        await Auth.SendAsync(HttpMethod.Post, $"/api/chat/rooms/{roomId}/members", new { userId = user.Id });
        if (ChatSvc.ActiveRoomId != roomId) return;
        addMemberOpen = false;
        addMemberQuery = "";
        addMemberResults = [];
        await ChatSvc.LoadActiveRoomAsync();
    }

    // ---- Mute Notifications (Fix 5) ----

    private async Task ToggleMuteRoom()
    {
        if (ChatSvc.ActiveRoomId is null) return;
        var currentRoom = ChatSvc.GroupRooms.Concat(ChatSvc.DirectRooms).FirstOrDefault(r => r.Id == ChatSvc.ActiveRoomId);
        if (currentRoom?.IsMuted == true)
            await Auth.SendAsync(HttpMethod.Delete, $"/api/chat/rooms/{ChatSvc.ActiveRoomId}/mute");
        else
            await Auth.SendAsync(HttpMethod.Post, $"/api/chat/rooms/{ChatSvc.ActiveRoomId}/mute", new { duration = "forever" });
        await ChatSvc.LoadRoomsAsync();
    }

    // ---- Archive Room (Fix 6) ----

    private async Task ArchiveRoom()
    {
        if (ChatSvc.ActiveRoomId is not { } roomId) return;
        await Auth.SendAsync(HttpMethod.Post, $"/api/chat/rooms/{roomId}/archive");
        if (ChatSvc.ActiveRoomId == roomId) CloseDetail();
        await ChatSvc.LoadRoomsAsync();
    }

    private bool dmUserBlocked;

    private async Task ClearRoomHistory()
    {
        if (ChatSvc.ActiveRoomId is not { } roomId) return;
        if (!await Confirm.AskAsync("Clear conversation history?", "Old messages will disappear only for you.", "Clear history")) return;
        using var res = await Auth.SendAsync(HttpMethod.Post, $"/api/chat/rooms/{roomId}/clear-history");
        if (!res.IsSuccessStatusCode) { Toasts.Show("Could not clear history.", ToastKind.Error); return; }
        await ChatSvc.LoadActiveRoomAsync();
        if (ChatSvc.ActiveRoomId == roomId) CloseDetail();
        Toasts.Show("Conversation history cleared for you.", ToastKind.Success);
    }

    private async Task ToggleBlockDmUser()
    {
        var other = ChatSvc.ActiveRoom?.Members.FirstOrDefault(m => m.UserId != GetCurrentUserId());
        if (other is null) return;
        var roomId = ChatSvc.ActiveRoomId;
        var block = !dmUserBlocked;
        var method = block ? HttpMethod.Post : HttpMethod.Delete;
        if (block && !await Confirm.AskAsync("Block contact?", $"{other.Name} will no longer be able to send you direct messages.", "Block")) return;
        using var res = await Auth.SendAsync(method, $"/api/chat/users/{other.UserId}/block");
        if (!res.IsSuccessStatusCode) { Toasts.Show("Could not update blocked contact.", ToastKind.Error); return; }
        if (ChatSvc.ActiveRoomId == roomId) dmUserBlocked = block;
        Toasts.Show(block ? "Contact blocked." : "Contact unblocked.", ToastKind.Success);
    }

    // ---- Read receipts toggle (reciprocal for DMs) ----

    private async Task ToggleReadReceiptsRoom()
    {
        if (ChatSvc.ActiveRoomId is null) return;
        var current = ChatSvc.GroupRooms.Concat(ChatSvc.DirectRooms)
            .FirstOrDefault(r => r.Id == ChatSvc.ActiveRoomId);
        bool next = !(current?.ReadReceiptsEnabled ?? true);
        await Auth.SendAsync(HttpMethod.Put, $"/api/chat/rooms/{ChatSvc.ActiveRoomId}/read-receipts", new { enabled = next });
        await ChatSvc.LoadRoomsAsync();
        await ChatSvc.LoadActiveRoomAsync();
    }

    private async Task TogglePin(IPop.Application.Chat.RoomListDto room)
    {
        if (room.IsPinned) await Auth.SendAsync(HttpMethod.Delete, $"/api/chat/rooms/{room.Id}/pin");
        else await Auth.SendAsync(HttpMethod.Post, $"/api/chat/rooms/{room.Id}/pin", new { });
        await ChatSvc.LoadRoomsAsync();
    }

    // ---- Hapus chat (room "..." menu) ----

    private IPop.Application.Chat.RoomListDto? deleteRoom;
    private bool deleteRoomCanPurge;
    private bool deleteRoomForAll;
    private bool deleteRoomBusy;
    private string deleteRoomConfirm = "";
    private string? deleteRoomError;

    private bool DeleteRoomReady => !deleteRoomForAll
        || string.Equals(deleteRoomConfirm.Trim(), deleteRoom?.Name?.Trim(), StringComparison.OrdinalIgnoreCase);

    private async Task OpenDeleteRoom(IPop.Application.Chat.RoomListDto room)
    {
        deleteRoom = room;
        deleteRoomForAll = false;
        deleteRoomConfirm = "";
        deleteRoomError = null;
        deleteRoomCanPurge = false;
        // Only a group's owner/admin may delete it for everyone; DMs are always "for me".
        if (room.Type == "group")
        {
            var role = room.Id == ChatSvc.ActiveRoomId ? ChatSvc.ActiveRoom?.CurrentUserRole
                : (await Auth.GetAsync<IPop.Application.Chat.ChatRoomDto>($"/api/chat/rooms/{room.Id}"))?.CurrentUserRole;
            if (deleteRoom?.Id != room.Id) return;   // the answer is for a dialog since closed or replaced
            deleteRoomCanPurge = role is "owner" or "admin";
        }
        StateHasChanged();
    }

    private async Task ConfirmDeleteRoom()
    {
        if (deleteRoom is not { } room || !DeleteRoomReady) return;
        deleteRoomBusy = true;
        deleteRoomError = null;
        try
        {
            using var res = deleteRoomForAll
                ? await Auth.SendAsync(HttpMethod.Post, $"/api/chat/rooms/{room.Id}/delete-for-everyone", new { confirmName = deleteRoomConfirm })
                : await Auth.SendAsync(HttpMethod.Post, $"/api/chat/rooms/{room.Id}/delete-for-me");
            if (!res.IsSuccessStatusCode)
            {
                deleteRoomError = res.StatusCode switch
                {
                    System.Net.HttpStatusCode.Forbidden => "You don't have permission to delete this chat.",
                    System.Net.HttpStatusCode.UnprocessableEntity when deleteRoomForAll => "The group name doesn't match, or this group belongs to a project.",
                    _ => "Couldn't delete the chat. Try again.",
                };
                return;
            }
            var forAll = deleteRoomForAll;
            deleteRoom = null;
            if (room.Id == ChatSvc.ActiveRoomId) { CloseDetail(); CloseActiveConversation(); }
            await ChatSvc.LoadRoomsAsync();
            Toasts.Show(forAll ? "Group deleted for all members." : "Chat deleted.", ToastKind.Success);
        }
        finally
        {
            deleteRoomBusy = false;
            StateHasChanged();
        }
    }

    private async Task ToggleMuteRoom(IPop.Application.Chat.RoomListDto room)
    {
        if (room.IsMuted)
            await Auth.SendAsync(HttpMethod.Delete, $"/api/chat/rooms/{room.Id}/mute");
        else
            await Auth.SendAsync(HttpMethod.Post, $"/api/chat/rooms/{room.Id}/mute", new { duration = "forever" });
        await ChatSvc.LoadRoomsAsync();
    }

    private async Task ArchiveRoomById(Guid roomId)
    {
        await Auth.SendAsync(HttpMethod.Post, $"/api/chat/rooms/{roomId}/archive");
        await ChatSvc.LoadRoomsAsync();
        await ChatSvc.LoadArchivedRoomsAsync();
    }

    private async Task UnarchiveRoom(Guid roomId)
    {
        await Auth.SendAsync(HttpMethod.Delete, $"/api/chat/rooms/{roomId}/archive");
        await ChatSvc.LoadRoomsAsync();
        await ChatSvc.LoadArchivedRoomsAsync();
    }

    // Arsip tetap bisa dibuka (PRD: riwayat tetap dapat dibuka) — membuka ruang
    // arsip tidak mengeluarkannya dari arsip; itu aksi tombol Unarchive terpisah.
    private void OpenArchivedRoom(Guid roomId) => OpenRoom(roomId);

    // ipop-47b: pager for the archived list — rooms past the first page were unreachable
    // by any other path (search and the main list exclude archived ids).
    private async Task LoadMoreArchived() => await ChatSvc.LoadMoreArchivedAsync();

    // ---- Pin Message (Fix 7) ----

    private bool IsMsgPinned(Guid msgId) => pinnedMessages.Any(p => p.MessageId == msgId);

    private async Task PinMessage(Guid msgId)
    {
        ctxMsgId = null;
        if (ChatSvc.ActiveRoomId is null) return;
        var unpin = IsMsgPinned(msgId);
        var res = await Auth.SendAsync(unpin ? HttpMethod.Delete : HttpMethod.Post, $"/api/chat/rooms/{ChatSvc.ActiveRoomId}/pins/{msgId}");
        if (res.StatusCode == System.Net.HttpStatusCode.Forbidden)
            Toasts.Show(unpin ? "Only whoever pinned it or a group admin can unpin this message." : "You can't pin messages in this conversation.", ToastKind.Error);
        else if (!res.IsSuccessStatusCode)
            Toasts.Show(unpin ? "Could not unpin that message." : "Could not pin that message.", ToastKind.Error);
        // Show "X pinned/unpinned a message" now; the hub echo of it is deduped by id.
        // Applying raises PinnedChanged, which already reloads the pin list.
        else if (await ChatSvc.ApplyPinResponseAsync(res, msgId, !unpin))
            return;
        await LoadPinnedMessagesAsync();
    }

    // ---- Simpan Pesan (bookmark pribadi) ----
    // Simpanan bersifat pribadi: tidak mengubah tampilan ruang, tidak menyiarkan
    // apa pun. POST /api/chat/saved/{messageId}.

    private async Task SaveMessage(Guid msgId)
    {
        ctxMsgId = null;
        if (ChatSvc.ActiveRoomId is null) return;
        try
        {
            var res = await Auth.SendAsync(HttpMethod.Post, $"/api/chat/saved/{msgId}");
            if (res.IsSuccessStatusCode)
                Toasts.Show("Message saved to your personal saved list.", ToastKind.Success);
            else
                Toasts.Show("Could not save message.", ToastKind.Error);
        }
        catch
        {
            Toasts.Show("Failed to save message. Please try again.", ToastKind.Error);
        }
    }

    private async Task StartCallWith(Guid? userId)
    {
        if (userId is not { } id || id == Guid.Empty)
        {
            Toasts.Show("Could not start call: the contact is missing.", ToastKind.Error);
            return;
        }
        var room = await CallStateSvc.CreateAsync(id.ToString("D"));
        if (room is null)
        {
            var msg = !string.IsNullOrWhiteSpace(CallStateSvc.LastError)
                ? CallStateSvc.LastError
                : "Could not start call. Make sure the contact is registered and active.";
            Toasts.Show(msg, ToastKind.Error);
        }
    }
}
