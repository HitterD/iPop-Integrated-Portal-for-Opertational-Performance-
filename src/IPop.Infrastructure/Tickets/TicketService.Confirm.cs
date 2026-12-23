using IPop.Application.Tickets;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Tickets;

/// POST api/tickets/{id}/confirm (BIGIS 417): the requester says a RESOLVED ticket is solved and iDesk closes it. iDesk
/// trusts iPop for who that is, so the NIK is read from the signed-in user's own account and never taken from the request.
public sealed partial class TicketService
{
    /// How long to look for the real outcome after iDesk's answer was lost; the person is waiting.
    private static readonly TimeSpan LookAgain = TimeSpan.FromSeconds(10);

    public async Task<TicketConfirmOutcome> ConfirmAsync(Guid userId, Guid id, CancellationToken ct = default)
    {
        var mine = await db.Tickets.AsNoTracking().Where(t => t.Id == id && t.UserId == userId && t.RemovedAt == null)
            .Select(t => new { t.Status, t.IdeskTicketId, t.User.Nik }).FirstOrDefaultAsync(ct);
        if (mine is null) return new(TicketConfirmKind.NotFound);
        if (mine.Status != TicketStatus.Resolved || mine.IdeskTicketId is null) return NotWaiting(mine.Status);

        // From here a closed tab must not stop it halfway: closing is final in iDesk.
        var r = await idesk.ConfirmResolutionAsync(mine.IdeskTicketId, mine.Nik, CancellationToken.None);
        switch (r.Outcome)
        {
            case IdeskOutcome.Ok:
                await TakeConfirmedAsync(id, r.Value!);
                return await ConfirmedAsync(userId, id);
            case IdeskOutcome.Forbidden: return new(TicketConfirmKind.NotRequester);
            case IdeskOutcome.Conflict: return new(TicketConfirmKind.StillRunning);
            case IdeskOutcome.NotRegistered: return new(TicketConfirmKind.NotRegistered);
            case IdeskOutcome.NotConfigured: return new(TicketConfirmKind.NotConfigured);
        }

        // Refused, gone, or no answer (iDesk may still have closed it): the ticket itself tells which.
        var now = await ReadAgainAsync(id);
        if (now is null) return new(TicketConfirmKind.NotFound);
        if (r.Outcome is IdeskOutcome.Rejected)
            return now == TicketStatus.Resolved ? new(TicketConfirmKind.Rejected) : NotWaiting(now);
        if (now == TicketStatus.Closed) return await ConfirmedAsync(userId, id);
        return now == TicketStatus.Resolved ? new(TicketConfirmKind.Unreachable) : NotWaiting(now);
    }

    private static TicketConfirmOutcome NotWaiting(string status) => new(TicketConfirmKind.NotResolved, Message: status switch
    {
        TicketStatus.Closed => "This ticket is already closed.",
        TicketStatus.Cancelled => "This ticket was cancelled.",
        _ => "This ticket is open again, so there is nothing to confirm yet.",
    });

    private async Task<TicketConfirmOutcome> ConfirmedAsync(Guid userId, Guid id) =>
        new(TicketConfirmKind.Confirmed, await GetAsync(userId, id, CancellationToken.None));

    /// iDesk's answer is the ticket, now closed. The timeline line comes with its ticket.closed webhook.
    private async Task TakeConfirmedAsync(Guid id, IdeskTicket it)
    {
        var row = await db.Tickets.FirstAsync(t => t.Id == id, CancellationToken.None);
        var was = row.Status;
        Apply(row, it);
        row.RefreshedAt = DateTime.UtcNow;
        var visitMoved = calendar is not null && await calendar.SyncVisitAsync(row, CancellationToken.None);
        await TargetNotifications.SaveSkippingDeletedAsync(db, CancellationToken.None);
        await SettleNeedsAsync(row, was);   // now: the webhook finds the ticket closed already and would leave it
        if (visitMoved) await CalendarChangedAsync(row.UserId, null, CancellationToken.None);
        await ChangedAsync(row.UserId, null, row.Id, CancellationToken.None);
    }

    /// The ticket's status after asking iDesk again (unchanged when it can't be reached); null once it is gone.
    private async Task<string?> ReadAgainAsync(Guid id)
    {
        using var limit = new CancellationTokenSource(LookAgain);
        try { await RefreshAsync(id, TimeSpan.Zero, limit.Token); }
        catch (OperationCanceledException) { db.ChangeTracker.Clear(); }
        return await db.Tickets.AsNoTracking().Where(t => t.Id == id && t.RemovedAt == null).Select(t => t.Status).FirstOrDefaultAsync();
    }
}
