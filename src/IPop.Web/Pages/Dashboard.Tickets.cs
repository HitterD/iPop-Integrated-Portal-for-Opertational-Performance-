using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

/// "Confirm" on a resolved ticket in Needs your attention. iPop's server confirms at iDesk as the signed-in user.
public partial class Dashboard
{
    [Inject] private TicketApi TicketCalls { get; set; } = default!;

    /// Tickets iDesk won't close from here: the request behind them still runs (their button opens iDesk), or this
    /// person did not report them (their button opens the ticket page).
    private readonly HashSet<Guid> runningTickets = [], notMyTickets = [];

    private bool CanConfirm(AttentionDto a) => a.RefId is { } id && !runningTickets.Contains(id) && !notMyTickets.Contains(id);

    private string? IdeskLinkOf(AttentionDto a) =>
        a is { Kind: "ticket", RefId: { } id, ActionUrl: { Length: > 0 } url } && runningTickets.Contains(id) ? url : null;

    private async Task ConfirmTicket(AttentionDto a)
    {
        var key = AttKey(a);
        if (a.RefId is not { } id || !working.Add(key)) return;
        try
        {
            var r = await TicketCalls.ConfirmAsync(id);
            if (stopped) return;
            if (r.Status == TicketCallStatus.StillRunning) runningTickets.Add(id);
            else if (r.Status == TicketCallStatus.NotRequester) notMyTickets.Add(id);
            if (r.Status is not (TicketCallStatus.Ok or TicketCallStatus.NotResolved or TicketCallStatus.NotFound))
            {
                Toasts.Show(TicketConfirmText.Failed(r.Status), ToastKind.Error);
                return;
            }

            if (r.Status == TicketCallStatus.Ok) { finished.Add(key); Toasts.Show(TicketConfirmText.Done, ToastKind.Success); StateHasChanged(); }
            else Toasts.Show(r.Error?.Message ?? TicketConfirmText.Failed(r.Status), ToastKind.Info);
            try { await JS.InvokeVoidAsync("ipopDash.leave", (object)new[] { key }); } catch (JSException) { }
            if (data is { } d) data = d with { Attention = d.Attention.Where(x => !(x.Kind == "ticket" && x.RefId == id)).ToList() };
        }
        finally { working.Remove(key); finished.Remove(key); }
        await LoadAsync(own: true);
    }
}
