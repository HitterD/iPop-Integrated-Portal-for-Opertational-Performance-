using System.Runtime.CompilerServices;
using IPop.Application.Chat;

namespace IPop.Web.Services;

/// User id → member lookup for the open room, built once per member list instead of scanning
/// <c>Members</c> for every bubble (a 256-member group with ~200 rows on screen was 50k
/// comparisons per render). Keyed by the list instance: ChatState swaps the list whenever
/// membership or presence changes, so a stale index can never outlive its list.
public static class ChatMemberIndex
{
    private static readonly ConditionalWeakTable<IReadOnlyList<MemberDto>, Dictionary<Guid, MemberDto>> Cache = new();

    /// The member with this user id, or null (left the group, or no room loaded yet).
    public static MemberDto? Find(ChatRoomDto? room, Guid userId)
    {
        if (room is null || userId == Guid.Empty) return null;
        var members = room.Members;
        if (members.Count == 0) return null;
        var index = Cache.GetValue(members, static list =>
        {
            var map = new Dictionary<Guid, MemberDto>(list.Count);
            foreach (var m in list) map.TryAdd(m.UserId, m); // first wins, like FirstOrDefault did
            return map;
        });
        return index.GetValueOrDefault(userId);
    }
}
