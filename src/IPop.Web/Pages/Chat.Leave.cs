using IPop.Application.Chat;
using IPop.Web.Models;

namespace IPop.Web.Pages;

public partial class Chat
{
    /// Phone contact-info subtitle for a DM: "Online · Finance". A partner on leave shows the department only; the pill under
    /// it (ChatInfoPhone) carries "On leave · back Mon 21 Dec".
    private string? InfoSubtitle(MemberDto? infoDm)
    {
        if (infoDm is null) return null;
        var dept = dmPerson is not null && !string.IsNullOrWhiteSpace(dmPerson.Department) && dmPerson.Department != "—" ? dmPerson.Department : null;
        if (LeaveLabel.Is(infoDm.PresenceStatus)) return dept;
        return PresenceLabel(infoDm.PresenceStatus, infoDm.LastSeenAt) + (dept is null ? "" : $" · {dept}");
    }
}
