// Confirming a resolved ticket from its page. iPop's server does it as the signed-in user; the page only names the ticket.
using IPop.Application.Tickets;
using IPop.Web.Services;

namespace IPop.Web.Pages;

public partial class Tickets
{
    private Guid? confirming;
    /// Why the open ticket could not be confirmed; shown in its callout.
    private TicketCallStatus? confirmFailed;

    private async Task ConfirmResolvedAsync(TicketDetailDto t)
    {
        if (confirming is not null) return;
        confirming = t.Id;
        confirmFailed = null;
        StateHasChanged();
        var r = await Api.ConfirmAsync(t.Id);
        confirming = null;
        if (disposed) return;
        if (r.Status == TicketCallStatus.Ok) Toasts.Show(TicketConfirmText.Done, ToastKind.Success);
        else if (r.Status == TicketCallStatus.NotResolved) Toasts.Show(r.Error?.Message ?? "This ticket isn't waiting for you any more.", ToastKind.Info);
        else if (Id == t.Id) confirmFailed = r.Status;
        // Re-reads the list and the open ticket: a closed one leaves "Needs you", its steps and pill move on.
        if (r.Status is TicketCallStatus.Ok or TicketCallStatus.NotResolved or TicketCallStatus.NotFound) await OnLiveChangedAsync(t.Id);
        StateHasChanged();
    }
}
