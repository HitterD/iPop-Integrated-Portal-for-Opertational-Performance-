using IPop.Application.Tickets;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Tickets;

/// GET api/idesk/tickets/{id} (Notifier v5, BIGIS 71): status, priority, SLA due, category, unit, reporter, description
/// and the latest public comment for the Inbox reading pane. Read-only: nothing is marked read here.
public sealed partial class TicketService
{
    public async Task<IdeskDetailOutcome> GetIdeskDetailAsync(Guid userId, Guid id, CancellationToken ct = default)
    {
        // My own ticket (the requester): from the mirror, by iPop id or by its iDesk id.
        var idStr = id.ToString("D");
        var own = await db.Tickets.AsNoTracking()
            .FirstOrDefaultAsync(t => t.UserId == userId && t.RemovedAt == null && (t.Id == id || t.IdeskTicketId == idStr), ct);
        if (own is not null) return new(IdeskPreviewKind.Ok, await OwnDetailAsync(own, userId, ct));

        // Someone else's ticket: only for its assignee / requester, or a person iPop notified about it.
        var (kind, it, user, message) = await AuthorizeIdeskTicketAsync(userId, id, ct);
        if (kind != IdeskPreviewKind.Ok) return new(kind, Message: message);

        var unit = it!.RequesterNik is null ? null : await db.Users.AsNoTracking()
            .Where(u => u.Nik == it.RequesterNik && u.Department != null)
            .Select(u => u.Department!.Name).FirstOrDefaultAsync(ct);
        var (last, unavailable) = await LastCommentAsync(it.TicketNumber ?? idStr, it.RequesterName, user!.Name, ct);
        return new(IdeskPreviewKind.Ok, new IdeskTicketDetailDto(
            it.TicketId, it.TicketNumber, it.Title, HumanizeStatus(it.Status), HumanizeStatus(it.Priority), it.SlaTarget,
            Clean(it.Category), it.Module, unit, it.RequesterName, it.CreatedAt, Clean(it.Description), it.AssigneeName,
            last, it.Url, unavailable));
    }

    private async Task<IdeskTicketDetailDto> OwnDetailAsync(Ticket t, Guid userId, CancellationToken ct)
    {
        var me = await db.Users.AsNoTracking().Where(u => u.Id == userId)
            .Select(u => new { u.Name, Unit = u.Department != null ? u.Department.Name : null }).FirstOrDefaultAsync(ct);
        TicketMessageDto? last = null;
        var unavailable = false;
        if (t.TicketNumber is not null && !IsPending(t.Status))
            (last, unavailable) = await LastCommentAsync(t.TicketNumber, me?.Name, me?.Name, ct);
        // iDesk unreachable: the last preview the webhook brought.
        if (last is null && t.LastMessagePreview is not null)
            last = new TicketMessageDto("last", t.LastMessageSender, false, t.LastMessagePreview, [], t.LastMessageAt ?? t.UpdatedAt);
        return new IdeskTicketDetailDto(
            t.IdeskTicketId ?? t.Id.ToString("D"), t.TicketNumber, t.Title, HumanizeStatus(t.Status), HumanizeStatus(t.Priority), t.SlaTarget,
            Clean(t.Category), t.ModuleName, me?.Unit, me?.Name, t.CreatedAt, Clean(t.Description), t.AssigneeName,
            last, HttpIdeskClient.PublicLink(t.Url), unavailable && last is null);
    }

    /// The newest public message of the ticket (internal notes never come from iDesk).
    private async Task<(TicketMessageDto? Last, bool Unavailable)> LastCommentAsync(string ticketRef, string? requesterName, string? viewerName, CancellationToken ct)
    {
        var mr = await idesk.GetMessagesAsync(ticketRef, ct);
        if (!mr.Ok || mr.Value is null) return (null, true);
        var m = mr.Value.Messages.OrderBy(x => x.CreatedAt).LastOrDefault();
        if (m is null) return (null, false);
        var sender = m.FromRequester ? (string.IsNullOrWhiteSpace(m.SenderName) ? requesterName ?? "Requester" : m.SenderName) : m.SenderName;
        var mine = !string.IsNullOrWhiteSpace(viewerName) && !string.IsNullOrWhiteSpace(sender)
            && string.Equals(sender.Trim(), viewerName.Trim(), StringComparison.OrdinalIgnoreCase);
        return (new TicketMessageDto(m.Id, sender, mine, m.Content, m.Attachments, m.CreatedAt), false);
    }
}
