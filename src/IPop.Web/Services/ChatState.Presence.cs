using IPop.Application.Chat;

namespace IPop.Web.Services;

public partial class ChatState
{
    private void OnPresenceChanged(Guid userId, string status)
    {
        // Patch the pushed status into the room lists (DM partner) and the open room's
        // members, so dots, header status and "N online" update without a reload.
        // The event is about anybody in the company: render only when it moved something shown here.
        RememberPushedPresence(userId, status);
        var (direct, groups, archived, open) = (DirectRooms, GroupRooms, ArchivedRooms, ActiveRoom);
        DirectRooms = PatchRoomPresence(direct, userId, status);
        GroupRooms = PatchRoomPresence(groups, userId, status);
        ArchivedRooms = PatchRoomPresence(archived, userId, status);
        if (open is not null) ActiveRoom = PatchMemberPresence(open, userId, status);
        if (!ReferenceEquals(direct, DirectRooms) || !ReferenceEquals(groups, GroupRooms)
            || !ReferenceEquals(archived, ArchivedRooms) || !ReferenceEquals(open, ActiveRoom)) StateChanged?.Invoke();
        RefreshBackOn(userId, status);
    }

    internal static List<RoomListDto> PatchRoomPresence(List<RoomListDto> rooms, Guid userId, string status)
    {
        var i = rooms.FindIndex(r => r.Type == "dm" && r.RecipientUserId == userId && r.PresenceStatus != status);
        if (i < 0) return rooms;
        var copy = new List<RoomListDto>(rooms);
        // A person has one DM with the viewer, but patch every match in case of duplicates.
        for (; i < copy.Count; i++)
            if (copy[i].Type == "dm" && copy[i].RecipientUserId == userId
                && copy[i].PresenceStatus != status)
                copy[i] = copy[i] with { PresenceStatus = status, BackOn = KeepBackOn(status, copy[i].BackOn) };
        return copy;
    }

    /// OnlineCount mirrors the server (ChatService.GetRoomAsync): members whose status is "on".
    internal static ChatRoomDto PatchMemberPresence(ChatRoomDto room, Guid userId, string status)
    {
        if (!room.Members.Any(m => m.UserId == userId && m.PresenceStatus != status))
            return room;
        var members = room.Members
            .Select(m => m.UserId == userId
                // Going offline live: they were here until just now.
                ? m with { PresenceStatus = status, LastSeenAt = status == "off" ? DateTime.UtcNow : m.LastSeenAt, BackOn = KeepBackOn(status, m.BackOn) }
                : m)
            .ToList();
        return room with { Members = members, OnlineCount = members.Count(m => m.PresenceStatus == "on") };
    }
}
