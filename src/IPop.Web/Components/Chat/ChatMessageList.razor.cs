using IPop.Application.Chat;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace IPop.Web.Components.Chat;

public partial class ChatMessageList : IAsyncDisposable
{
    [Parameter] public ElementReference ListElement { get; set; }
    [Parameter] public Guid? RoomId { get; set; }
    [Parameter] public ChatRoomDto? Room { get; set; }
    [Parameter] public IReadOnlyList<MessageDto> Messages { get; set; } = Array.Empty<MessageDto>();
    [Parameter] public Guid CurrentUserId { get; set; }
    [Parameter] public ChatLoadError RoomError { get; set; }
    [Parameter] public ChatLoadError OlderError { get; set; }
    [Parameter] public bool IsLoadingMessages { get; set; }
    [Parameter] public bool HasOlderMessages { get; set; }
    [Parameter] public bool LoadingOlder { get; set; }
    [Parameter] public string RoomColor { get; set; } = "";
    [Parameter] public string? RoomPhotoUrl { get; set; }
    [Parameter] public string RoomInitials { get; set; } = "";
    [Parameter] public string RoomName { get; set; } = "";
    [Parameter] public string? TypingLabel { get; set; }

    [Parameter] public Guid? UnreadDividerMsgId { get; set; }
    [Parameter] public Guid? MToolsMsgId { get; set; }
    [Parameter] public Guid? ReactPickerMsgId { get; set; }
    [Parameter] public Guid? EditingMsgId { get; set; }
    /// The message whose edit was just saved (a short outline).
    [Parameter] public Guid? FlashMsgId { get; set; }
    [Parameter] public Guid? ExpandedThreadId { get; set; }
    [Parameter] public bool IsPhone { get; set; }
    [Parameter] public string[] ReactEmojis { get; set; } = [];

    [Parameter] public Func<DateTime, string> FormatDateSep { get; set; } = dt => dt.ToString("MMM d");
    [Parameter] public Func<Guid, bool> IsFresh { get; set; } = _ => false;
    [Parameter] public Func<Guid, bool> IsPinned { get; set; } = _ => false;
    [Parameter] public Func<Guid, bool> CanPin { get; set; } = _ => false;
    [Parameter] public Func<Guid, bool> IsPending { get; set; } = _ => false;
    [Parameter] public Func<Guid, bool> IsFailed { get; set; } = _ => false;
    [Parameter] public Func<Guid, string?> SendFailureText { get; set; } = _ => null;
    [Parameter] public Func<MessageDto, string> A11yLabel { get; set; } = _ => "";

    [Parameter] public EventCallback OnRetryRoom { get; set; }
    [Parameter] public EventCallback OnRetryOlder { get; set; }
    [Parameter] public EventCallback OnLoadOlder { get; set; }
    [Parameter] public EventCallback<Guid> OnToggleMobileTools { get; set; }
    [Parameter] public EventCallback<(Guid, MouseEventArgs)> OnCtx { get; set; }
    [Parameter] public EventCallback<(Guid, MouseEventArgs)> OnCtxFromButton { get; set; }
    [Parameter] public EventCallback<Guid> OnToggleReactPicker { get; set; }
    [Parameter] public EventCallback<(Guid, string)> OnQuickReact { get; set; }
    [Parameter] public EventCallback<Guid> OnStartReply { get; set; }
    [Parameter] public EventCallback<Guid> OnPin { get; set; }
    [Parameter] public EventCallback<Guid?> OnOpenProfile { get; set; }
    [Parameter] public EventCallback<Guid> OnOpenThread { get; set; }
    [Parameter] public EventCallback<Guid> OnOpenForward { get; set; }
    [Parameter] public EventCallback<Guid> OnOpenReply { get; set; }
    [Parameter] public EventCallback<(AttachmentDto, IReadOnlyList<AttachmentDto>)> OnOpenAttachment { get; set; }
    [Parameter] public EventCallback<Guid> OnRetryFailed { get; set; }
    [Parameter] public EventCallback<Guid> OnRestoreFailed { get; set; }

    private ChatWindowSlice _slice;
    private Guid? _lastRoomId;
    private Guid? _firstMsgId;
    private int _lastTotal;
    private double _avgHeightPx = ChatWindowRange.DefaultRowHeightPx;
    private bool _avgLocked;
    private Guid? _activeToolsMsgId;
    private DotNetObjectReference<ChatMessageList>? _self;
    private string? _boundListId;
    private ElementReference _boundList;
    private (int Start, int End, int Total, string? StartDay)? _syncedState;
    private bool _iconsDue;
    private bool _suppressAutoShift;
    private bool _disposed;

    public ChatWindowSlice ActiveSlice => _slice;
    public int TopSpacerPx => ChatWindowRange.SpacerPx(_slice.Start, _avgHeightPx);
    public int BottomSpacerPx => ChatWindowRange.SpacerPx(Messages.Count - _slice.End, _avgHeightPx);
    public bool IsWindowed => _slice.Start > 0 || _slice.End < Messages.Count;

    private string? StartDayLabel =>
        _slice.Start > 0 && _slice.Start < Messages.Count
            ? FormatDateSep(Messages[_slice.Start].CreatedAt)
            : null;

    protected override void OnParametersSet()
    {
        var total = Messages.Count;
        var firstId = total > 0 ? Messages[0].Id : (Guid?)null;
        if (RoomId != _lastRoomId)
        {
            _lastRoomId = RoomId;
            _firstMsgId = firstId;
            _syncedState = null;
            _avgHeightPx = ChatWindowRange.DefaultRowHeightPx;
            _avgLocked = false;
            _activeToolsMsgId = null;
            _slice = ChatWindowRange.Tail(total);
            _lastTotal = total;
            _iconsDue = true;
            return;
        }
        var prepended = _firstMsgId is not null && firstId is not null && firstId != _firstMsgId && total > _lastTotal;
        var next = ChatWindowRange.SyncTotal(_slice, _lastTotal, total, prepended);
        if (next != _slice) _iconsDue = true;
        _slice = next;
        _firstMsgId = firstId;
        _lastTotal = total;
    }

    private void ActivateTools(Guid msgId)
    {
        if (_activeToolsMsgId == msgId) return;
        _activeToolsMsgId = msgId;
    }

    [JSInvokable]
    public Task OnHoverMsg(string msgId)
    {
        if (_disposed || !Guid.TryParse(msgId, out var id) || _activeToolsMsgId == id)
            return Task.CompletedTask;
        _activeToolsMsgId = id;
        return InvokeAsync(StateHasChanged);
    }

    protected override Task OnAfterRenderAsync(bool firstRender) =>
        _boundListId is not null ? SyncElementAsync(_boundList) : SyncElementAsync(ListElement);

    public async Task SyncElementAsync(ElementReference listElement)
    {
        if (_disposed || listElement.Id is not { } id) return;
        try
        {
            var startDay = StartDayLabel;
            var state = (_slice.Start, _slice.End, Messages.Count, startDay);
            if (id != _boundListId)
            {
                _self ??= DotNetObjectReference.Create(this);
                _boundList = listElement;
                _boundListId = id;
                _syncedState = state;
                await JS.InvokeVoidAsync("ipop.chatWindow.bind", listElement, _self,
                    _slice.Start, _slice.End, Messages.Count, startDay);
            }
            else if (_syncedState != state)
            {
                _syncedState = state;
                var suppress = _suppressAutoShift;
                _suppressAutoShift = false;
                await JS.InvokeVoidAsync("ipop.chatWindow.update", listElement,
                    _slice.Start, _slice.End, Messages.Count, startDay, suppress);
            }
            if (_iconsDue)
            {
                _iconsDue = false;
                await JS.InvokeVoidAsync("ipop.icons", listElement);
            }
        }
        catch (JSException) { }
        catch (JSDisconnectedException) { }
    }

    [JSInvokable]
    public void SetAvgHeight(double avgHeightPx)
    {
        if (_avgLocked || avgHeightPx is < 24 or > 600) return;
        _avgHeightPx = avgHeightPx;
        _avgLocked = true;
    }

    [JSInvokable]
    public Task OnWindowShift(int dir, double avgHeightPx)
    {
        if (_disposed) return Task.CompletedTask;
        // Lock avg once cleanly; avoid shrinking an existing TopSpacerPx abruptly mid-scroll.
        if (!_avgLocked && _slice.Start == 0 && avgHeightPx is >= 24 and <= 600)
        {
            _avgHeightPx = avgHeightPx;
            _avgLocked = true;
        }
        var next = ChatWindowRange.Shift(_slice, dir, Messages.Count);
        if (next == _slice) return Task.CompletedTask;
        _slice = next;
        _iconsDue = true;
        return InvokeAsync(StateHasChanged);
    }

    [JSInvokable]
    public Task OnWindowJump(int targetIndex, double avgHeightPx)
    {
        if (_disposed) return Task.CompletedTask;
        if (!_avgLocked && avgHeightPx is >= 24 and <= 600)
        {
            _avgHeightPx = avgHeightPx;
            _avgLocked = true;
        }
        var next = ChatWindowRange.CenterAt(targetIndex, Messages.Count);
        if (next == _slice) return Task.CompletedTask;
        _slice = next;
        _iconsDue = true;
        return InvokeAsync(StateHasChanged);
    }

    /// <summary>Ensure message at <paramref name="index"/> is inside the rendered window before jumping to it.</summary>
    public bool EnsureIndexRendered(int index)
    {
        if (index < 0 || index >= Messages.Count) return false;
        if (index >= _slice.Start && index < _slice.End) return false;
        _slice = ChatWindowRange.CenterAt(index, Messages.Count);
        _iconsDue = true;
        _suppressAutoShift = true;
        StateHasChanged();
        return true;
    }

    /// <summary>Reset window to the newest tail before scrolling to bottom / jumping to latest.</summary>
    public bool EnsureTailRendered()
    {
        var tail = ChatWindowRange.Tail(Messages.Count);
        if (tail == _slice) return false;
        _slice = tail;
        _iconsDue = true;
        _suppressAutoShift = true;
        StateHasChanged();
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        try { if (_boundListId is not null) await JS.InvokeVoidAsync("ipop.chatWindow.unbind", _boundList); }
        catch (JSException) { }
        catch (JSDisconnectedException) { }
        _self?.Dispose();
    }
}
