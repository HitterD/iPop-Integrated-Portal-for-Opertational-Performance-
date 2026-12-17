using System.Runtime.CompilerServices;
using IPop.Application.Chat;

namespace IPop.Web.Services;

/// NIK → member lookup for the open room, built once per member list instead of scanning
/// <c>Members</c> for every bubble (a 256-member group with ~200 rows on screen was 50k
/// comparisons per render). Keyed by the list instance: ChatState swaps the list whenever
/// membership or presence changes, so a stale index can never outlive its list.
public static class ChatMemberIndex
{
    private static readonly ConditionalWeakTable<IReadOnlyList<MemberDto>, Dictionary<string, MemberDto>> Cache = new();

    /// The member with this NIK, or null (left the group, or no room loaded yet).
    public static MemberDto? Find(ChatRoomDto? room, string? nik)
    {
        if (room is null || string.IsNullOrEmpty(nik)) return null;
        var members = room.Members;
        if (members.Count == 0) return null;
        var index = Cache.GetValue(members, static list =>
        {
            var map = new Dictionary<string, MemberDto>(list.Count, StringComparer.Ordinal);
            foreach (var m in list) map.TryAdd(m.Nik, m); // first wins, like FirstOrDefault did
            return map;
        });
        return index.GetValueOrDefault(nik);
    }
}
