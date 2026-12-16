using IPop.Web.Services;

namespace IPop.Web.Pages;

/// The open conversation as the reading pane shows it. The pane follows the message picked in the list (BIGIS 104),
/// so the "top" message is that one; only right after the reader's own reply does it become the reply that was sent.
public partial class Mail
{
    /// The top message of the open conversation: what the toolbar and slim header act on (Reply, Reply all, Forward).
    private MailDetail? threadNewest;
    private MailDetail ActionTarget => threadNewest is { } n && detail is not null && SameThread(n, detail) ? n : detail!;
    private static bool SameThread(MailDetail a, MailDetail b) => (a.ThreadRootId ?? a.Id) == (b.ThreadRootId ?? b.Id);

    private Task OnThreadNewest(MailDetail n)
    {
        threadNewest = n;
        StateHasChanged();
        return Task.CompletedTask;
    }

    /// Messages the pane covers (the selected one and everything before it), for the header's "· N messages".
    private int ThreadShown => threadStackRef?.ShownCount ?? 0;
}
