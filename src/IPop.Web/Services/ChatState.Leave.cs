using IPop.Web.Models;

namespace IPop.Web.Services;

public partial class ChatState
{
    /// A back-on day belongs to "leave" only: any other status drops it.
    internal static string? KeepBackOn(string status, string? backOn) => LeaveLabel.Is(status) ? backOn : null;

    /// presenceChanged carries a NIK and a status and no back-on day. When a DM partner or a member of the open room goes on
    /// leave the dot and "On leave" already show (patched above); the day is read from the server by reloading the room list
    /// (debounced, one fetch for a burst) and the open room's members. Nobody else's event costs a request, and the server
    /// stays the only place that decides what a colleague may see.
    private void RefreshBackOn(string nik, string status)
    {
        if (!LeaveLabel.Is(status)) return;
        var inMembers = ActiveRoom?.Members.Any(m => string.Equals(m.Nik, nik, StringComparison.OrdinalIgnoreCase)) == true;
        var partner = DirectRooms.Concat(GroupRooms).Concat(ArchivedRooms)
            .Any(r => r.Type == "dm" && string.Equals(r.RecipientNik, nik, StringComparison.OrdinalIgnoreCase));
        if (!inMembers && !partner) return;
        ScheduleRoomsReload();
        if (inMembers) _ = SafeAsync(() => LoadActiveRoomAsync());
    }
}
