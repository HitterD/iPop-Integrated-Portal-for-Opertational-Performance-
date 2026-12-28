namespace IPop.Web.Services;

/// What confirming a resolved ticket says, the same on the Dashboard and the ticket page.
public static class TicketConfirmText
{
    public const string Done = "Thanks for confirming. The ticket is closed.";

    public static string Failed(TicketCallStatus status) => status switch
    {
        TicketCallStatus.NotRequester => "Only the person who reported this ticket can confirm it.",
        TicketCallStatus.StillRunning => "The request behind this ticket is still running. Open it in iDesk to see what is left.",
        TicketCallStatus.NotRegistered => "Your iDesk account isn't active. Contact ICT to get this ticket closed.",
        TicketCallStatus.NotConfigured => "iDesk isn't configured on this server yet.",
        TicketCallStatus.NotFound => "This ticket isn't in iDesk any more.",
        TicketCallStatus.Unreachable => "Can't reach iDesk, so the ticket may not be confirmed yet. Try again shortly.",
        _ => "iDesk didn't accept the confirmation. Try again shortly.",
    };
}
