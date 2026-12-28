using Microsoft.AspNetCore.SignalR.Client;

namespace IPop.Web.Services;

public partial class ChatState
{
    /// presenceChanged/chatRoomsChanged pushes sent while the app hub was down are lost: re-read the room list and the
    /// open room's members (not its messages). While the chat hub is still down both are left to it: it reads them the
    /// moment it is back (RefreshCoreAsync), later than now, so reading them here too would be the same twice.
    private void OnAppHubReconnected()
    {
        if (_hub?.State != HubConnectionState.Connected) return;
        ScheduleRoomsReload();
        if (ActiveRoomId is not null) _ = SafeAsync(() => LoadActiveRoomAsync());
    }

    /// Single-flight: reconnect, initial-connect retry and tab-return can fire together; they
    /// share one resync instead of stacking duplicate room/history fetches.
    private Task? _resync;
    private Task RefreshOnReconnectAsync()
    {
        if (_resync is { IsCompleted: false }) return _resync;
        return _resync = RefreshCoreAsync();
    }

    private async Task RefreshCoreAsync()
    {
        // Subscribe first, read after: a connected hub joins its rooms a moment later (ChatHub.OnConnectedAsync) and answers
        // no call before that is done. What arrives from here on is pushed; what came earlier is in the reads below.
        // With no room open the call only waits. A failed join must not stop the reads.
        await SafeAsync(() => _hub!.InvokeAsync("JoinRoom", ActiveRoomId ?? Guid.Empty));
        await LoadRoomsAsync();
        await RestoreOutboxAsync();
        if (ActiveRoomId is not null)
        {
            await Task.WhenAll(LoadActiveRoomAsync(), LoadMessagesAsync(1));
            // Messages that landed while the hub was down arrived via the page-1 reload, not
            // newMessage, so nothing marked them read.
            await MarkActiveRoomReadAsync();
        }
        // Drain offline queue (Task 17.2)
        await DrainOfflineQueueAsync();
        await LoadSearchAndArchiveAsync();
    }

    /// chatRoomsChanged: reload only the room lists (debounced 300ms so a burst of mark-reads is
    /// one fetch). Never touches ActiveMessages or scroll.
    private void ScheduleRoomsReload()
    {
        _roomsReloadCts?.Cancel();
        var cts = _roomsReloadCts = new CancellationTokenSource();
        _ = Task.Delay(300, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled || !_auth.IsAuthenticated) return Task.CompletedTask;
            return SafeAsync(async () => { await LoadRoomsAsync(); await LoadSearchAndArchiveAsync(); });
        }, TaskScheduler.Default);
    }

    /// An active sidebar search stays applied (its unread counts / previews refresh too), and so does an opened archive.
    private async Task LoadSearchAndArchiveAsync()
    {
        if (RoomSearchResults is not null && _roomSearch.Length > 0) await SearchRoomsAsync(_roomSearch);
        if (ArchivedRooms.Count > 0 || ArchivedTotal > 0) await LoadArchivedRoomsAsync();
    }
}
