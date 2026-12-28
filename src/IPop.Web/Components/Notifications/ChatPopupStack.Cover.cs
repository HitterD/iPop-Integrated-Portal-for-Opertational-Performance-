using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Components.Notifications;

/// Phones hide the card under an open sheet or dialog (notif-toast.css). The page tells us when that
/// happens so the auto-hide timer waits.
public partial class ChatPopupStack
{
    private ElementReference _stackRef;
    private bool _coverWatched;

    private async Task SyncCoverWatchAsync()
    {
        var shown = Notifs.CurrentEnableNotifications && Notifs.ActiveChatPopup is not null;
        if (!shown)
        {
            // The next card is a new element and has to be watched again.
            _coverWatched = false;
            Notifs.SetChatPopupCovered(false);
            return;
        }
        if (_coverWatched || _module is null) return;
        _coverWatched = true;
        try { await _module.InvokeVoidAsync("watchCovered", _stackRef, _selfRef); }
        catch { /* best-effort interop: without it the timer just keeps running */ }
    }

    [JSInvokable]
    public Task OnPopupCovered(bool covered)
    {
        if (!_disposed && _coverWatched) Notifs.SetChatPopupCovered(covered);
        return Task.CompletedTask;
    }
}
