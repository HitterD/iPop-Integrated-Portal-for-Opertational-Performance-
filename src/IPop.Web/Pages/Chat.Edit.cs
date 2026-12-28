// Chat page — editing a message in the main composer (BIGIS 537).
//
// Part of the Chat partial class. While `edit` is set the composer's text and picked mentions belong
// to the edited message, so @mention, emoji and auto-grow work unchanged; the draft the composer had
// is held by the session and comes back when the edit ends. Drafts, typing and the link preview are
// off meanwhile.
using System.Net.Http.Json;
using IPop.Application.Chat;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Chat : IChatThreadEditHost
{
    private ChatEditSession? edit;
    private Guid? flashMsgId;
    /// What to do if "Discard changes?" is answered with Discard; null = not asking.
    private Func<Task>? afterDiscard;
    /// Put the caret at the end, size the box and bring the edited message into view after render.
    private bool editFocusPending;
    private bool composerGrowPending;
    private (MessageDto Reply, double X, double Y)? threadMenu;
    private bool threadMenuNeedsPlacement;
    private ElementReference threadMenuRef;

    private bool EditDirty => edit is not null && edit.IsDirty(messageText);
    private bool CanSaveEdit => edit is not null && edit.CanSave(messageText, ComposerWireText().Trim());

    // ---- What may be edited ----

    private bool CanEditMsg(Guid msgId)
        => ChatSvc.ActiveMessages.FirstOrDefault(x => x.Id == msgId) is { } m && CanEdit(m);

    /// Not before the room's draft is in the composer: cached history paints first, and an edit begun then would
    /// take the still empty composer for the draft. The rest of the open (mark read) does not hold it back.
    public bool CanEdit(MessageDto m)
        => openedRoomId == m.RoomId && draftPendingRoom != m.RoomId
           && ChatIdentity.IsOwn(m, GetCurrentUserId()) && !m.IsDeleted && !isRecordingVoice
           && !ChatSvc.IsPending(m.Id) && !ChatSvc.IsFailed(m.Id)
           && DateTime.UtcNow - m.CreatedAt < ChatEditRules.Window
           && ChatEditRules.IsEditable(m.Type, m.Content, m.Attachments.Count > 0, m.EditedAt);

    // ---- Start / end ----

    private void StartEdit(Guid msgId)
    {
        ctxMsgId = null;
        if (ChatSvc.ActiveMessages.FirstOrDefault(x => x.Id == msgId) is { } m) BeginEdit(m);
    }

    public void BeginEdit(MessageDto m)
    {
        ctxMsgId = null;
        threadMenu = null;
        if (edit?.Message.Id == m.Id) { FocusEdit(); StateHasChanged(); return; }
        _ = GuardDiscard(() => { EnterEdit(m); return Task.CompletedTask; });
        StateHasChanged();
    }

    private void EnterEdit(MessageDto m)
    {
        if (!CanEdit(m)) return;
        EndEdit();
        FlushComposerDraft();   // the typed draft is stored before the composer changes hands
        var placeholder = m.Attachments.Count > 0 && m.Content.Trim() == "(attachment)";
        var (text, mentions) = ComposerMentionModel.FromWire(placeholder ? "" : m.Content);
        edit = new ChatEditSession(m, text, mentions, messageText, pickedMentions);
        messageText = text;
        pickedMentions = [.. mentions];
        activeMention = null;
        CloseMentionPopup(true);
        pickerOpen = stickerOpen = plusMenuOpen = false;
        composerOverlayOpen = false;
        FocusEdit();
    }

    private void FocusEdit()
    {
        editFocusPending = true;
        focusComposerPending = false;
    }

    /// Leaves edit mode and gives the composer its draft back. Never asks.
    private void EndEdit()
    {
        if (edit is not { } session) return;
        edit = null;
        messageText = session.DraftText;
        pickedMentions = session.DraftMentions;
        activeMention = null;
        CloseMentionPopup(true);
        pickerOpen = false;
        composerGrowPending = true;
    }

    /// Runs <paramref name="then"/> now, or after "Discard" when the edit has unsaved changes.
    private async Task GuardDiscard(Func<Task> then)
    {
        if (EditDirty) { afterDiscard = then; return; }
        await then();
    }

    private void CancelEdit() => _ = GuardDiscard(() => { EndEdit(); focusComposerPending = focusComposerOnTouch = true; return Task.CompletedTask; });

    /// Phone: a route change is being undone (HoldForUnsavedEdit).
    private bool holdingRoute;

    private void KeepEditing()
    {
        holdingRoute = false;
        afterDiscard = null;
        jumpAfterOpen = null;   // the chat it was for is not being opened after all
        FocusEdit();
    }

    private async Task DiscardEdit()
    {
        var then = afterDiscard;
        afterDiscard = null;
        holdingRoute = false;
        EndEdit();
        if (then is not null) await then();
    }

    /// Phone: no navigation lock, so Back (or a tapped notification) away from a room with unsaved text is
    /// undone and asked about. True = the route change is being undone.
    private bool HoldForUnsavedEdit()
    {
        if (openedRoomId is not { } room || RoomId == room) { holdingRoute = false; return false; }
        if (holdingRoute) return true;   // the way back is already under way
        if (!Phone.IsPhone || !EditDirty) return false;
        holdingRoute = true;
        var target = Nav.Uri;
        afterDiscard = () => { Nav.NavigateTo(target, replace: true); return Task.CompletedTask; };
        Nav.NavigateTo($"/chat/{room}");
        return true;
    }

    /// Desktop: switching conversation (or page) with unsaved changes asks first. Sign-out is never held back.
    private void OnBeforeNavigation(LocationChangingContext context)
    {
        if (!EditDirty || !Auth.IsAuthenticated) return;
        var path = Nav.ToAbsoluteUri(context.TargetLocation).AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/login", StringComparison.OrdinalIgnoreCase)) return;
        if (openedRoomId is { } room && path.EndsWith($"/chat/{room}", StringComparison.OrdinalIgnoreCase)) return;
        context.PreventNavigation();
        var target = context.TargetLocation;
        // Back to the list replaces the entry, so the next Back does not return to the room.
        var toList = path.EndsWith("/chat", StringComparison.OrdinalIgnoreCase);
        afterDiscard = () => { Nav.NavigateTo(target, replace: toList); return Task.CompletedTask; };
        StateHasChanged();
    }

    // ---- Save ----

    private async Task SaveEdit()
    {
        if (edit is not { } session || !CanSaveEdit) return;
        if (!session.IsDirty(messageText)) { EndEdit(); focusComposerPending = focusComposerOnTouch = true; return; }

        var wire = ComposerMentionModel.ToWire(messageText.Trim(), ComposerMentionModel.Prune(messageText, pickedMentions));
        session.Busy = true;
        session.Failure = ChatEditFailure.None;
        activeMention = null;
        CloseMentionPopup(true);
        pickerOpen = false;
        StateHasChanged();

        var failure = ChatEditFailure.None;
        MessageDto? saved = null;
        try
        {
            using var res = await Auth.SendAsync(HttpMethod.Put,
                $"/api/chat/rooms/{session.Message.RoomId}/messages/{session.Message.Id}", new { content = wire });
            if (res.IsSuccessStatusCode)
            {
                try { saved = (await res.Content.ReadFromJsonAsync<MessageResultDto>())?.Message; }
                catch (Exception) { /* saved all the same: the hub's messageEdited redraws it */ }
            }
            else failure = ChatEditSession.Classify(res.StatusCode, await ReadEditError(res));
        }
        catch (Exception) { failure = ChatEditFailure.Retry; }

        if (saved is not null) ChatSvc.OnMessageEdited(saved);
        if (_disposed || !ReferenceEquals(edit, session)) return;   // the user left this edit meanwhile
        session.Busy = false;
        session.Failure = failure;
        afterDiscard = null;
        if (failure == ChatEditFailure.None)
        {
            EndEdit();
            _ = FlashSaved(session.Message.Id);
        }
        FocusEditOrComposer();
        StateHasChanged();
    }

    private void FocusEditOrComposer()
    {
        if (edit is not null) FocusEdit();
        else focusComposerPending = focusComposerOnTouch = true;
    }

    private static async Task<string?> ReadEditError(HttpResponseMessage res)
    {
        try { return (await res.Content.ReadFromJsonAsync<Dictionary<string, string?>>())?.GetValueOrDefault("message"); }
        catch (Exception) { return null; }
    }

    private async Task FlashSaved(Guid msgId)
    {
        flashMsgId = msgId;
        await Task.Delay(1300);
        if (flashMsgId != msgId) return;
        flashMsgId = null;
        if (!_disposed) StateHasChanged();
    }

    /// The quoted original in the edit bar.
    private static string EditQuote(MessageDto m)
        => ReplyQuote.Text(m.Type, m.Content, m.IsDeleted, 140, m.Attachments.FirstOrDefault()?.MimeType, m.Attachments.Count);

    private async Task GoToEdited()
    {
        if (edit is not { } session) return;
        if (session.IsThreadReply) await RevealEdited(center: true);
        else await JumpToMessage(session.Message.Id);
        FocusEdit();
    }

    // ---- ArrowUp in an empty composer: edit my last message ----

    [JSInvokable]
    public void OnJsEditLast()
    {
        if (edit is not null || messageText.Length > 0 || replyToMsg is not null) return;
        if (ChatSvc.ActiveMessages.LastOrDefault(CanEdit) is { } last) BeginEdit(last);
    }

    // ---- Thread replies ----

    public Guid? EditingMessageId => edit?.Message.Id;
    public Guid? FlashMessageId => flashMsgId;

    public void OpenReplyMenu(MessageDto reply, double x, double y)
    {
        CloseCtx();
        lastEscapeTicks = 0;
        threadMenu = (reply, x, y);
        threadMenuNeedsPlacement = true;
        StateHasChanged();
    }

    // ---- After render ----

    private async Task EditAfterRenderAsync()
    {
        if (focusFirstRoomPending && await A11yModuleAsync() is { } list)
        {
            focusFirstRoomPending = false;
            try { await list.InvokeVoidAsync("focusFirstRoom"); } catch (JSException) { }
        }
        if (threadMenu is { } menu && threadMenuNeedsPlacement)
        {
            threadMenuNeedsPlacement = false;
            try
            {
                await JS.InvokeVoidAsync("ipop.placeContextMenu", threadMenuRef, menu.X, menu.Y);
                if (await A11yModuleAsync() is { } m) await m.InvokeVoidAsync("focusFirst", threadMenuRef);
            }
            catch (JSException) { }
        }
        if (composerGrowPending)
        {
            composerGrowPending = false;
            await GrowComposer();
        }
        if (editFocusPending && edit is not null)
        {
            editFocusPending = false;
            await GrowComposer();
            try { await JS.InvokeVoidAsync("ipop.setCaret", composerRef, messageText.Length, messageText.Length); } catch (JSException) { }
            await RevealEdited(center: false);
        }
    }

    private async Task RevealEdited(bool center)
    {
        if (edit is null || await A11yModuleAsync() is not { } module) return;
        try { await module.InvokeVoidAsync("reveal", messagesRef, edit.Message.Id.ToString(), center); }
        catch (JSException) { }
    }
}
