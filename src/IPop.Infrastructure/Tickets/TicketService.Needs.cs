using IPop.Application.Notifications;
using IPop.Application.Tickets;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Tickets;

/// Needs action of tickets (notification contract, section 4). A chat message waits for the reader's reply, a resolved
/// ticket for its requester's confirmation; iDesk holds that one, so closed or reopened is how we learn it is answered.
/// Reading never ends either. Call everything here after the change is saved; none of it throws.
public sealed partial class TicketService
{
    private static bool IsOver(string status) => status is TicketStatus.Closed or TicketStatus.Cancelled;

    private static string MineKey(Guid mirrorId) => NotificationTargetKey.For("ticket", mirrorId);

    private static string? AgentKey(string? ideskTicketId) =>
        ideskTicketId is null ? null : NotificationTargetKey.Of(IdeskTargetPrefix + NormalizeId(ideskTicketId));

    private static bool SamePerson(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private Task ResolveReplyAsync(Guid userId, string? key) =>
        needs is null || key is null ? Task.CompletedTask
            : needs.ResolveAsync([userId], key, NotificationNeed.Reply, CancellationToken.None);

    /// The mirror was saved; <paramref name="was"/> is its status before (null = new). Also marks a resolved ticket that
    /// nobody told us about (webhook lost): its earlier notifications start waiting, without a new one.
    private Task SettleNeedsAsync(Ticket row, string? was) => NeedsHelper.QuietlyAsync(_log, "ticket status", async () =>
    {
        if (needs is null) return;
        if (row.RemovedAt != null || (IsOver(row.Status) && row.Status != was)) await EndNeedsAsync(row);
        else if (row.Status == TicketStatus.Resolved)
            await needs.RequireAsync([row.UserId], MineKey(row.Id), NotificationNeed.Reply, null, CancellationToken.None);
        else if (was == TicketStatus.Resolved) await ResolveReplyAsync(row.UserId, MineKey(row.Id));
    });

    /// Closed, cancelled or gone: nothing is left to answer, for the requester and for the technician.
    private async Task EndNeedsAsync(Ticket row)
    {
        await ResolveReplyAsync(row.UserId, MineKey(row.Id));
        await EndAgentNeedsAsync(row.IdeskTicketId);
    }

    /// Technicians have no mirror: whoever still waits on the iDesk link.
    private Task EndAgentNeedsAsync(string? ideskTicketId) => NeedsHelper.QuietlyAsync(_log, "ticket over", async () =>
    {
        if (needs is null || AgentKey(ideskTicketId) is not { } key) return;
        var people = await db.NotificationDeliveries.AsNoTracking()
            .Where(d => d.Needs == NotificationNeed.Reply && d.NeedsResolvedAt == null && d.TargetKey == key)
            .Select(d => d.UserId).Distinct().ToListAsync();
        if (people.Count > 0) await needs.ResolveAsync(people, key, NotificationNeed.Reply, CancellationToken.None);
    });

    /// What a webhook means for the technician, also when the requester has no iPop account. Claimed by event id where
    /// a redelivery could otherwise close a question asked since.
    private async Task SettleTechnicianAsync(string eventId, string kind, IdeskTicket it, WebhookMessage? message,
        string? previousNik, CancellationToken ct)
    {
        if (kind == "message_created")
        {
            if (message is { FromRequester: false } answer)
                await ClaimAndRunAsync("answer:" + eventId, () => AnsweredInIdeskAsync(it, answer), ct);
        }
        else if (IsOver(it.Status)) await EndAgentNeedsAsync(it.TicketId);
        else if (kind == "assigned" && previousNik is not null && previousNik != it.AssigneeNik)
            await ClaimAndRunAsync("handover:" + eventId, () => HandedOverAsync(it.TicketId, previousNik), ct);
    }

    /// The ticket moved to somebody else: the previous technician no longer owes an answer.
    private Task HandedOverAsync(string ideskTicketId, string previousNik) => NeedsHelper.QuietlyAsync(_log, "ticket handed over", async () =>
    {
        if (await db.Users.AsNoTracking().Where(u => u.Nik == previousNik).Select(u => (Guid?)u.Id).FirstOrDefaultAsync() is { } previous)
            await ResolveReplyAsync(previous, AgentKey(ideskTicketId));
    });

    /// A reply sent from iPop or the toast. The requester's reply to a resolved ticket is not the confirmation.
    private Task RepliedAsync(Guid userId, Guid? mirrorId, string? mirrorStatus, string? ideskTicketId) =>
        NeedsHelper.QuietlyAsync(_log, "ticket reply", async () =>
        {
            if (mirrorId is not { } id) await ResolveReplyAsync(userId, AgentKey(ideskTicketId));
            else if (mirrorStatus != TicketStatus.Resolved) await ResolveReplyAsync(userId, MineKey(id));
        });

    /// A reply typed in iDesk itself. The webhook only names the sender, and others may write on the requester's side
    /// too, so only the requester's or the assigned technician's own name counts.
    private Task AnsweredInIdeskAsync(IdeskTicket it, WebhookMessage message) => NeedsHelper.QuietlyAsync(_log, "reply in iDesk", async () =>
    {
        if (needs is null) return;
        if (message.FromRequester)
        {
            if (it.Status == TicketStatus.Resolved || !SamePerson(message.Sender, it.RequesterName)) return;
            var mine = await db.Tickets.AsNoTracking()
                .Where(t => t.IdeskTicketId == it.TicketId || (it.ExternalRef != null && t.ExternalRef == it.ExternalRef))
                .Select(t => new { t.Id, t.UserId }).FirstOrDefaultAsync();
            if (mine is not null) await ResolveReplyAsync(mine.UserId, MineKey(mine.Id));
        }
        else if (it.AssigneeNik is not null && SamePerson(message.Sender, it.AssigneeName)
            && await db.Users.AsNoTracking().Where(u => u.Nik == it.AssigneeNik).Select(u => (Guid?)u.Id).FirstOrDefaultAsync() is { } agent)
            await ResolveReplyAsync(agent, AgentKey(it.TicketId));
    });

    /// Waits left on tickets that are already over: an update that failed, or a ticket closed before this existed.
    private Task SweepOverNeedsAsync() => NeedsHelper.QuietlyAsync(_log, "tickets already over", async () =>
    {
        if (needs is null) return;
        var keys = await db.NotificationDeliveries.AsNoTracking()
            .Where(d => d.Needs == NotificationNeed.Reply && d.NeedsResolvedAt == null && d.TargetKey != null && d.TargetKey.StartsWith("ticket:"))
            .Select(d => d.TargetKey!).Distinct().ToListAsync();
        if (keys.Count == 0) return;
        var ids = keys.Select(k => Guid.TryParse(k["ticket:".Length..], out var id) ? id : Guid.Empty).ToList();
        var over = await db.Tickets.AsNoTracking()
            .Where(t => ids.Contains(t.Id) && (t.RemovedAt != null || t.Status == TicketStatus.Closed || t.Status == TicketStatus.Cancelled))
            .ToListAsync();
        foreach (var row in over) await EndNeedsAsync(row);
    });
}
