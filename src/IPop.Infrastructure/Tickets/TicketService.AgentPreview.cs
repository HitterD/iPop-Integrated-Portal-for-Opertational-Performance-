using IPop.Application.Tickets;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Tickets;

public sealed partial class TicketService
{
    /// Live ticket facts and public conversation for the assigned agent (/idesk/tickets/{id}),
    /// who has no local mirror row in db.Tickets. Authorizes via iDesk assignee/requester NIK or
    /// an existing notification delivery for this iDesk ticket.
    public async Task<IdeskPreviewOutcome> GetIdeskPreviewAsync(Guid userId, Guid ideskTicketId, CancellationToken ct = default)
    {
        var (kind, it, user, message) = await AuthorizeIdeskTicketAsync(userId, ideskTicketId, ct);
        if (kind != IdeskPreviewKind.Ok) return new(kind, Message: message);
        var idStr = ideskTicketId.ToString("D");

        var mr = await idesk.GetMessagesAsync(it!.TicketNumber ?? idStr, ct);
        var msgs = mr.Ok && mr.Value is not null
            ? mr.Value.Messages.Select(m =>
            {
                var mine = !m.FromRequester
                    && !string.IsNullOrWhiteSpace(m.SenderName)
                    && string.Equals(m.SenderName.Trim(), user!.Name.Trim(), StringComparison.OrdinalIgnoreCase);
                var sender = m.FromRequester
                    ? (string.IsNullOrWhiteSpace(m.SenderName) ? it.RequesterName ?? "Requester" : m.SenderName)
                    : m.SenderName;
                return new TicketMessageDto(m.Id, sender, mine, m.Content, m.Attachments, m.CreatedAt);
            }).ToList()
            : [];

        return new(IdeskPreviewKind.Ok, new IdeskTicketPreviewDto(
            it!.TicketId,
            it.TicketNumber,
            it.Status,
            it.Priority,
            it.AssigneeName,
            msgs,
            MessagesUnavailable: !mr.Ok));
    }

    private sealed record Viewer(string Nik, string Name);

    /// The iDesk ticket, if this user may see it: the assignee or requester by NIK, or someone iPop notified about it.
    private async Task<(IdeskPreviewKind Kind, IdeskTicket? Ticket, Viewer? User, string? Message)> AuthorizeIdeskTicketAsync(
        Guid userId, Guid ideskTicketId, CancellationToken ct)
    {
        if (!idesk.IsConfigured)
            return (IdeskPreviewKind.NotConfigured, null, null, "iDesk is not configured on this server.");

        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new Viewer(u.Nik, u.Name))
            .FirstOrDefaultAsync(ct);
        if (user is null) return (IdeskPreviewKind.NotFound, null, null, null);

        var idStr = ideskTicketId.ToString("D");
        var prefix = IdeskTargetPrefix + idStr;
        var updateUrl = prefix + IdeskUpdateSuffix;

        var hasNotification = await db.NotificationDeliveries.AsNoTracking()
            .AnyAsync(d => d.UserId == userId
                && d.Request.TargetUrl != null
                && (d.Request.TargetUrl == prefix || d.Request.TargetUrl == updateUrl), ct);

        var tr = await idesk.GetTicketAsync(idStr, ct);
        if (tr.Outcome == IdeskOutcome.NotFound) return (IdeskPreviewKind.NotFound, null, null, null);
        if (!tr.Ok || tr.Value is null) return (IdeskPreviewKind.Unreachable, null, null, tr.Message);

        var it = tr.Value;
        var isAssignee = !string.IsNullOrWhiteSpace(it.AssigneeNik)
            && string.Equals(it.AssigneeNik, user.Nik, StringComparison.OrdinalIgnoreCase);
        var isRequester = !string.IsNullOrWhiteSpace(it.RequesterNik)
            && string.Equals(it.RequesterNik, user.Nik, StringComparison.OrdinalIgnoreCase);

        return !isAssignee && !isRequester && !hasNotification
            ? (IdeskPreviewKind.NotFound, null, null, null)
            : (IdeskPreviewKind.Ok, it, user, null);
    }
}
