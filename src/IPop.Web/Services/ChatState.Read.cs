using IPop.Application.Chat;
using Microsoft.AspNetCore.SignalR.Client;

namespace IPop.Web.Services;

// Reading a chat changes one row of the room list, so it does not re-read the list. Anything the row alone cannot
// answer (an unread mention, a newer message, a list that is being read right now) still does.
public partial class ChatState
{
    /// How far this user has read each room, as told by the server or done in this tab.
    private readonly Dictionary<Guid, DateTime> _readUpTo = [];
    private int _roomsBeingRead;

    /// A live message carries full ticks, the database microseconds.
    private static readonly TimeSpan ClockGrain = TimeSpan.FromMilliseconds(1);

    private bool IsReadUpTo(Guid roomId, DateTime at) => _readUpTo.TryGetValue(roomId, out var read) && at - read < ClockGrain;

    /// chatRoomRead: this user read the room up to `readAt`, in this or another tab, the Notifier or the phone.
    internal void OnRoomRead(Guid roomId, DateTime readAt)
    {
        if (!_readUpTo.TryGetValue(roomId, out var before) || readAt > before) _readUpTo[roomId] = readAt;
        // The same room can be in the list, the archive and the search results. An answer already on its way may be older than this read.
        bool found = false, cleared = true, changed = ClearEndedMutes();
        var hits = RoomSearchResults?.ToList();
        foreach (var list in new[] { DirectRooms, GroupRooms, ArchivedRooms, hits ?? [] })
        {
            var idx = list.FindIndex(r => r.Id == roomId);
            if (idx < 0) continue;
            found = true;
            var row = list[idx];
            if (row.HasUnreadMention) cleared = false;
            else if (row.UnreadCount == 0) continue;
            else if (row.LastMessageAt is { } last && IsReadUpTo(roomId, last)) { list[idx] = row with { UnreadCount = 0 }; changed = true; }
            else cleared = false;
        }
        if (_roomsBeingRead > 0 || !found || !cleared) ScheduleRoomsReload();
        if (!changed) return;
        RoomSearchResults = hits;
        RoomListChanged?.Invoke();
        StateChanged?.Invoke();
    }

    /// A mute that ran out while the page is open: the pages show the row's IsMuted, and only the server used to clear it, on the
    /// next read of the list. True when a row changed.
    private bool ClearEndedMutes()
    {
        var now = DateTime.UtcNow;
        var changed = false;
        var hits = RoomSearchResults?.ToList();
        foreach (var list in new[] { DirectRooms, GroupRooms, ArchivedRooms, hits ?? [] })
            for (var i = 0; i < list.Count; i++)
                if (list[i] is { IsMuted: true, MuteExpiresAt: { } end } && end <= now)
                {
                    list[i] = list[i] with { IsMuted = false, MuteExpiresAt = null };
                    changed = true;
                }
        if (changed) RoomSearchResults = hits;
        return changed;
    }

    private RoomsRead BeginRoomsRead() { _roomsBeingRead++; return new RoomsRead(this); }

    private sealed class RoomsRead(ChatState chat) : IDisposable
    {
        public void Dispose() => chat._roomsBeingRead--;
    }

    /// For a page that only needs the names: the hub keeps a loaded list current, so it is read only when there is none
    /// or the hub is down.
    public async Task EnsureRoomsAsync()
    {
        if (!RoomsLoaded || RoomsError != ChatLoadError.None || _hub?.State != HubConnectionState.Connected) { await LoadRoomsAsync(); return; }
        if (!ClearEndedMutes()) return;
        RoomListChanged?.Invoke();
        StateChanged?.Invoke();
    }
}
