using IPop.Application.Chat;
using IPop.Application.Chat.Mentions;

namespace IPop.Web.Services;

/// Resolves mention tokens against the open room, for message bubbles and thread replies.
public sealed class RoomMentionDirectory : IMentionDirectory
{
    private static ChatRoomDto? _cachedRoom;
    private static RoomMentionDirectory? _cached;
    private readonly Dictionary<Guid, (string Nik, string Name, bool Active)> _map = [];

    private RoomMentionDirectory(ChatRoomDto? room)
    {
        foreach (var x in room?.MentionDirectory ?? []) _map[x.UserId] = (x.Nik, x.Name, x.IsActive);
    }

    /// Built once per room snapshot, not once per message.
    public static RoomMentionDirectory For(ChatRoomDto? room)
    {
        if (ReferenceEquals(room, _cachedRoom) && _cached is not null) return _cached;
        _cachedRoom = room;
        return _cached = new RoomMentionDirectory(room);
    }

    /// Room members' full names, so legacy plain-text "@Full Name" highlights as one unit.
    /// Only needed when the text actually has a loose '@' that is not a token.
    public static IReadOnlyList<LegacyMention>? LegacyNames(ChatRoomDto? room, string content)
        => room?.MentionDirectory is { Count: > 0 } dir && content.Replace("@[", "").Contains('@')
            ? dir.Select(d => new LegacyMention(d.Nik, d.Name, d.UserId)).ToList()
            : null;

    public bool TryResolve(Guid userId, out string nik, out string name, out bool isActive)
    {
        if (_map.TryGetValue(userId, out var v)) { (nik, name, isActive) = v; return true; }
        (nik, name, isActive) = ("", "", false);
        return false;
    }
}
