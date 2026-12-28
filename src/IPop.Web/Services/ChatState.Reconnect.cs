using Microsoft.AspNetCore.SignalR.Client;

namespace IPop.Web.Services;

public partial class ChatState
{
    /// presenceChanged/chatRoomsChanged pushes sent while the app hub was down are lost: re-read the room list and the
    /// open room's members (not its messages). While the chat hub is still down the list is left to it: it reads the
    /// list the moment it is back (RefreshCoreAsync), later than now, so reading it here too would be the same twice.
    private void OnAppHubReconnected()
    {
        if (_hub?.State == HubConnectionState.Connected) ScheduleRoomsReload();
        if (ActiveRoomId is not null) _ = SafeAsync(() => LoadActiveRoomAsync());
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
