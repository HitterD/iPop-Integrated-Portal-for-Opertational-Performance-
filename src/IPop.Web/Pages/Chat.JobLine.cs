using IPop.Application.Chat;

namespace IPop.Web.Pages;

public partial class Chat
{
    /// DM header sub-line after the presence: "Position · Department" from the room payload (Position only for an Admin viewer, the
    /// server filters it). Until the payload has a Department, the Department of the profile fetch keeps the old behaviour.
    private string? DmHeaderJobLine(MemberDto dmMember)
    {
        if (ChatJobLine.Of(dmMember) is { } line) return line;
        var dept = dmPerson?.Department;
        return !string.IsNullOrWhiteSpace(dept) && dept != "—" ? dept : null;
    }
}
