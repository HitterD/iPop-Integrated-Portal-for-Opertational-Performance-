using IPop.Application.Chat;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace IPop.Web.Components.Notifications;

public partial class ChatPopupStack
{
    internal const string JsModulePath = "./js/notif-chat-popup.js?v=20261223-ncpsheet";

    private DotNetObjectReference<ChatPopupStack>? _selfRef;
    private IJSObjectReference? _module;
    private ElementReference _replyInputRef;
    private bool _iconsDirty = true;
    private bool _focusReplyPending;
    private bool _lastRenderedPaused;
    private bool _disposed;

    private bool _replyOpen;
    private Guid? _replyRoomId;
    private string _replyText = "";
    private string? _replyError;
    private bool _sending;

    protected override void OnInitialized()
    {
        Notifs.BindChatContext(
            () => Chat.ActiveRoomId,
            CurrentRelativePath,
            FindRoom);

        Notifs.ChatPopupsChanged += OnChatPopupsChanged;
        Notifs.ChatPopupTimerTick += OnChatPopupTimerTick;
        Notifs.PreferencesChanged += OnPreferencesChanged;
        Chat.RoomListChanged += OnChatRoomListChanged;
        Nav.LocationChanged += OnNavLocationChanged;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_disposed) return;

        if (firstRender)
        {
            try
            {
                _selfRef = DotNetObjectReference.Create(this);
                _module = await JS.InvokeAsync<IJSObjectReference>("import", JsModulePath);
                var focused = await _module.InvokeAsync<bool>("watchTabFocus", _selfRef);
                Notifs.SetTabFocused(focused);
            }
            catch
            {
                // Best-effort in SSR/unit tests without real ES modules.
            }
        }

        await SyncCoverWatchAsync();

        if (_iconsDirty && Notifs.ActiveChatPopup is not null)
        {
            _iconsDirty = false;
            _lastRenderedPaused = Notifs.IsChatPopupPaused;
            try { await JS.InvokeVoidAsync("ipop.icons"); } catch { }
        }

        if (_focusReplyPending && _module is not null)
        {
            _focusReplyPending = false;
            try { await _module.InvokeVoidAsync("focusElement", _replyInputRef); } catch { }
        }
    }

    [JSInvokable]
    public Task OnTabFocusChanged(bool focused)
    {
        Notifs.SetTabFocused(focused);
        return Task.CompletedTask;
    }

    private string CurrentRelativePath() => "/" + Nav.ToBaseRelativePath(Nav.Uri);

    private RoomListDto? FindRoom(Guid roomId)
        => Chat.DirectRooms.FirstOrDefault(r => r.Id == roomId)
           ?? Chat.GroupRooms.FirstOrDefault(r => r.Id == roomId);

    private void OnChatPopupsChanged()
    {
        _ = InvokeAsync(() =>
        {
            if (_disposed) return;
            var activeRoomId = Notifs.ActiveChatPopup?.RoomId;
            if (_replyOpen && activeRoomId != _replyRoomId)
            {
                _replyOpen = false;
                _replyRoomId = null;
                _replyText = "";
                _replyError = null;
                _sending = false;
            }
            _iconsDirty = true;
            StateHasChanged();
        });
    }

    private void OnChatPopupTimerTick()
    {
        _ = InvokeAsync(() =>
        {
            if (_disposed) return;
            if (_lastRenderedPaused != Notifs.IsChatPopupPaused)
                _iconsDirty = true;
            StateHasChanged();
        });
    }

    private void OnPreferencesChanged() => _ = InvokeAsync(() =>
    {
        if (_disposed) return;
        _iconsDirty = true;
        StateHasChanged();
    });

    private void OnChatRoomListChanged()
        => _ = InvokeAsync(() => Notifs.SyncRoomsSnapshot(Chat.DirectRooms.Concat(Chat.GroupRooms)));

    private void OnNavLocationChanged(object? sender, LocationChangedEventArgs e)
        => _ = InvokeAsync(() => Notifs.OnLocationChanged(CurrentRelativePath()));

    private void ToggleReplyAsync(Guid roomId)
    {
        if (_replyOpen && _replyRoomId == roomId)
        {
            CloseReply();
            return;
        }
        _replyOpen = true;
        _replyRoomId = roomId;
        _replyText = "";
        _replyError = null;
        _focusReplyPending = true;
        _iconsDirty = true;
        Notifs.SetChatPopupReplyActive(true);
    }

    private void CloseReply()
    {
        _replyOpen = false;
        _replyRoomId = null;
        _replyText = "";
        _replyError = null;
        _sending = false;
        Notifs.SetChatPopupReplyActive(false);
    }

    private void OnReplyInput(ChangeEventArgs e)
    {
        _replyText = e.Value?.ToString() ?? "";
        _replyError = null;
        Notifs.SetChatPopupReplyActive(true);
        if (_replyRoomId is { } rid) Notifs.SetChatPopupDraft(rid, !string.IsNullOrWhiteSpace(_replyText));
    }

    private async Task OnReplyKeyDown(KeyboardEventArgs e)
    {
        if (e.IsComposing) return; // Enter / Escape there belong to the input method
        if (e.Key == "Escape")
        {
            CloseReply();
            return;
        }
        if (e.Key == "Enter" && !e.ShiftKey && _replyRoomId is { } rid)
        {
            await SubmitReplyAsync(rid);
        }
    }

    private async Task SubmitReplyAsync(Guid roomId)
    {
        if (_sending) return;
        _sending = true;
        _replyError = null;
        try
        {
            var result = await Notifs.ReplyToChatPopupAsync(roomId, _replyText);
            if (result.Success)
            {
                CloseReply();
                Toasts.Show("Reply sent", ToastKind.Success);
            }
            else
            {
                _replyError = result.ErrorMessage ?? "Couldn't send the reply.";
            }
        }
        finally
        {
            _sending = false;
        }
    }

    private async Task HandleOpenChatAsync(Guid roomId, string targetUrl)
    {
        // Navigate first: the popup is dismissed at once, and a slow mark-read must not move the page later,
        // over a chat picked in the meantime.
        var read = Notifs.OpenChatPopupAsync(roomId);
        var dest = string.IsNullOrWhiteSpace(targetUrl) ? $"/chat/{roomId:D}" : targetUrl;
        Nav.NavigateTo(IPop.Application.Notifications.OpenTarget.Safe(dest));
        await read;
    }

    private async Task HandleMarkReadAsync(Guid roomId)
    {
        if (!await Notifs.MarkChatPopupReadAsync(roomId))
            Toasts.Show("Couldn't mark the chat as read.", ToastKind.Error);
    }

    private async Task HandleSnoozeAsync(Guid roomId)
    {
        var result = await Notifs.SnoozeChatPopupAsync(roomId, TimeSpan.FromHours(1));
        Toasts.Show(result switch
        {
            ChatPopupSnooze.Muted => "Chat muted for 1 hour",
            ChatPopupSnooze.KeptLongerMute => "Chat stays muted as before",
            _ => "Couldn't mute the chat. Popups are hidden in this tab only."
        }, result == ChatPopupSnooze.MuteFailed ? ToastKind.Error : ToastKind.Info);
    }

    private void ToggleOthersExpanded() => SetOthersExpanded(!Notifs.IsChatPopupOthersExpanded);

    private void SetOthersExpanded(bool expanded)
    {
        _iconsDirty = true;
        Notifs.SetChatPopupOthersExpanded(expanded);
        StateHasChanged();
    }

    private void PromoteOtherRoom(Guid roomId)
    {
        _iconsDirty = true;
        Notifs.PromoteChatPopup(roomId);
    }

    private string TimerStatusLabel()
    {
        if (Notifs.IsChatPopupReplyActive) return "Auto-hide 8s · Replying";
        if (Notifs.IsChatPopupHovered) return "Auto-hide 8s · Paused on hover";
        if (Notifs.IsChatPopupOthersExpanded) return "Auto-hide 8s · Paused";
        return "Auto-hide 8s";
    }

    private string FormatDrawerPreview(ChatPopupRoom room)
    {
        if (!Notifs.CurrentShowPreview) return "New unread message";
        var latest = room.Messages.LastOrDefault();
        if (latest is null) return "New unread message";
        return room.IsGroup ? $"{latest.SenderName}: {latest.Text}" : latest.Text;
    }

    private static string FormatRelativeTime(DateTime dt)
    {
        var diff = DateTime.Now - dt;
        if (diff.TotalSeconds < 60) return "Just now";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}m ago";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}h ago";
        return dt.ToString("dd MMM", System.Globalization.CultureInfo.InvariantCulture);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        Notifs.SetChatPopupCovered(false);

        Notifs.UnbindChatContext();
        Notifs.ChatPopupsChanged -= OnChatPopupsChanged;
        Notifs.ChatPopupTimerTick -= OnChatPopupTimerTick;
        Notifs.PreferencesChanged -= OnPreferencesChanged;
        Chat.RoomListChanged -= OnChatRoomListChanged;
        Nav.LocationChanged -= OnNavLocationChanged;

        if (_module is not null)
        {
            try { await _module.InvokeVoidAsync("unwatchTabFocus"); } catch { }
            try { await _module.InvokeVoidAsync("unwatchCovered"); } catch { }
            try { await _module.DisposeAsync(); } catch { }
            _module = null;
        }
        _selfRef?.Dispose();
        _selfRef = null;
    }
}
