using IPop.Application.Chat;
using IPop.Infrastructure.Calendar;

namespace IPop.Infrastructure.Chat;

public sealed partial class ChatService
{
    /// The member list with "leave" laid over each member who is on leave today (and their back-on day). The status each
    /// member already carries (on/away/busy/off) is the one the overlay sits on.
    private static List<MemberDto> ApplyLeave(List<MemberDto> members, IReadOnlyDictionary<Guid, LeaveStatus> everyone)
    {
        if (everyone.Count == 0) return members;
        for (var i = 0; i < members.Count; i++)
        {
            var (status, backOn) = ChatLeave.Overlay(members[i].PresenceStatus, members[i].UserId, everyone);
            if (backOn is not null || status != members[i].PresenceStatus) members[i] = members[i] with { PresenceStatus = status, BackOn = backOn };
        }
        return members;
    }
}
