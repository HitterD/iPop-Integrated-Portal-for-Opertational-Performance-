namespace IPop.Application.Tickets;

/// Realtime event sent to the ticket owner (payload { id }) after any change to their tickets.
public static class TicketEvents
{
    public const string Changed = "tickets.changed";
    public const string BadgeKey = "tickets";
}

public enum TicketCreateKind { Created, Queued, Invalid, Rejected, NotRegistered, NotConfigured }

/// Created = 201, Queued = 202 (kept as SENDING, retried in the background), Invalid = our own
/// validation (400), Rejected = iDesk said 400, NotRegistered = 422, NotConfigured = 503.
public sealed record TicketCreateOutcome(TicketCreateKind Kind, TicketDetailDto? Ticket = null, string? Message = null, string? Field = null);

public enum TicketRetryKind { Sent, NotFound, NotFailed, Unreachable, Rejected, NotRegistered, NotConfigured }

public sealed record TicketRetryOutcome(TicketRetryKind Kind, TicketDetailDto? Ticket = null, string? Message = null);

public enum TicketDiscardKind { Discarded, NotFound, NotPending }

public enum TicketWebhookKind { Applied, Duplicate, UnknownRequester, Invalid }

public enum TicketReplyKind { Sent, Invalid, NotFound, NotSent, Rejected, NotConfigured, Unreachable }
public sealed record TicketReplyOutcome(TicketReplyKind Kind, string? Message);

/// NotResolved: not waiting for a confirmation (already closed, or reopened). StillRunning: the hardware/access request
/// behind the ticket is not finished. Rejected: any other no from iDesk.
public enum TicketConfirmKind { Confirmed, NotFound, NotResolved, NotRequester, StillRunning, NotRegistered, Rejected, NotConfigured, Unreachable }
public sealed record TicketConfirmOutcome(TicketConfirmKind Kind, TicketDetailDto? Ticket = null, string? Message = null);

public enum IdeskPreviewKind { Ok, NotFound, NotConfigured, Unreachable }
public sealed record IdeskPreviewOutcome(IdeskPreviewKind Kind, IdeskTicketPreviewDto? Preview = null, string? Message = null);
public sealed record IdeskDetailOutcome(IdeskPreviewKind Kind, IdeskTicketDetailDto? Detail = null, string? Message = null);

public interface ITicketService
{
    /// Null when iDesk is unreachable or not configured and nothing is cached.
    Task<IReadOnlyList<TicketModuleDto>?> GetModulesAsync(CancellationToken ct = default);
    Task<TicketListDto> ListAsync(Guid userId, bool openOnly, CancellationToken ct = default);
    /// Pulls ?nik=&state=all from iDesk into the mirror, then lists like ListAsync. Open tickets the list leaves out
    /// are read one by one: by <paramref name="refreshLater"/> after the answer when given, else before it.
    Task<TicketListDto> SyncAsync(Guid userId, bool openOnly, CancellationToken ct = default,
        Action<IReadOnlyList<Guid>>? refreshLater = null);
    Task<TicketDetailDto?> GetAsync(Guid userId, Guid id, CancellationToken ct = default);
    /// The ticket's public chat (read from iDesk); clears its unread reply count. Null = not my ticket.
    /// peek = a preview (Notifier popup): nothing is marked read until the person acts on it.
    Task<TicketMessagesDto?> GetMessagesAsync(Guid userId, Guid id, CancellationToken ct = default, bool peek = false);
    /// Re-reads one ticket from iDesk into the mirror (no notifications). True when something changed.
    Task<bool> RefreshAsync(Guid id, CancellationToken ct = default);
    Task<TicketCreateOutcome> CreateAsync(Guid userId, CreateTicketRequest req, CancellationToken ct = default);
    Task<TicketRetryOutcome> RetryAsync(Guid userId, Guid id, CancellationToken ct = default);
    Task<TicketDiscardKind> DiscardAsync(Guid userId, Guid id, CancellationToken ct = default);
    /// A text reply from the iPop Notifier: ticketRef is my ticket's id, or (assigned agent) the iDesk ticket id.
    Task<TicketReplyOutcome> ReplyAsync(Guid userId, string ticketRef, string content, Guid? clientRequestId = null, CancellationToken ct = default);
    /// The requester confirms that their RESOLVED ticket is solved; iDesk closes it. userId = the signed-in user.
    Task<TicketConfirmOutcome> ConfirmAsync(Guid userId, Guid id, CancellationToken ct = default);
    /// The body must already be signature-checked.
    Task<TicketWebhookKind> ApplyWebhookAsync(string body, CancellationToken ct = default);
    /// One outbox pass: resend due SENDING tickets, give up on those older than 24 h. Returns tickets touched.
    Task<int> ProcessOutboxAsync(DateTime now, CancellationToken ct = default);
    /// One reconcile pass over open tickets (silent). Returns tickets changed.
    Task<int> ReconcileAsync(CancellationToken ct = default);
    /// Assigned agent's live preview (ticket facts + public messages) for /idesk/tickets/{id}.
    Task<IdeskPreviewOutcome> GetIdeskPreviewAsync(Guid userId, Guid ideskTicketId, CancellationToken ct = default);
    /// Ticket facts for the Notifier reading pane (GET api/idesk/tickets/{id}): id = my ticket's iPop id, or an iDesk
    /// ticket id I am the requester or assignee of, or was notified about. NotFound for anyone else.
    Task<IdeskDetailOutcome> GetIdeskDetailAsync(Guid userId, Guid id, CancellationToken ct = default);
}
