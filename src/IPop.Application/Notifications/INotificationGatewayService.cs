namespace IPop.Application.Notifications;

/// <summary>
/// Intelligent Notification Gateway — the single API internal apps (HRIS/ERP/CRM) use to
/// deliver notifications centrally. Implemented in IPop.Infrastructure.
/// </summary>
public interface INotificationGatewayService
{
    /// <summary>
    /// Authenticates a client by (ClientId, Secret) + allowed-IP + allowed-event-type checks.
    /// Returns null when the credentials are invalid or the client is inactive.
    /// </summary>
    Task<NotificationGatewayClientInfo?> AuthenticateClientAsync(string clientId, string secret, string? remoteIp, CancellationToken ct);

    /// <summary>
    /// Enqueues a request: expands targeting into per-recipient deliveries, assigns the
    /// lifecycle statuses, and (v1 stub) delivers each delivery in-line. Idempotent by
    /// (ClientId, IdempotencyKey) — a resend returns the original request.
    /// </summary>
    Task<NotificationEnqueueResult> EnqueueAsync(Guid clientId, NotificationEnqueueRequest req, CancellationToken ct);

    /// <summary>
    /// Marks a delivery as read (recipient opened the notification client-side).
    /// </summary>
    Task<NotificationDeliveryState?> MarkReadAsync(Guid requestId, Guid userId, CancellationToken ct);

    /// <summary>
    /// Marks every currently-unread delivery for a user as read (the notification-center
    /// "mark all read" action). Returns the number of deliveries updated by this call.
    /// </summary>
    Task<int> MarkAllReadAsync(Guid userId, CancellationToken ct);

    /// <summary>
    /// Marks a delivery as acknowledged (recipient explicitly confirmed receipt).
    /// Acknowledged is terminal — it also implies read.
    /// </summary>
    Task<NotificationDeliveryState?> MarkAcknowledgedAsync(Guid requestId, Guid userId, CancellationToken ct);

    /// <summary>
    /// Moves a failed delivery to the dead-letter state ("failed"); a retry before the
    /// attempt budget runs out stays "queued" with next attempt scheduled.
    /// </summary>
    Task<NotificationDeliveryState?> RetryDeliveryAsync(Guid requestId, Guid userId, CancellationToken ct);

    /// <summary>
    /// Publishes a notification from an internal application module (Mail, Projects, News, System, Chat)
    /// without requiring HTTP/Secret authentication. Automatically provisions or ensures client identity.
    /// </summary>
    Task<NotificationEnqueueResult> PublishInternalAsync(
        string clientSlug,
        string eventType,
        string title,
        string message,
        NotificationTarget target,
        string priority = "normal",
        string? targetUrl = null,
        CancellationToken ct = default);

    /// <summary>
    /// Same as <see cref="PublishInternalAsync(string,string,string,string,NotificationTarget,string,string?,CancellationToken)"/>
    /// with a caller-chosen idempotency key (scoped to the module). A worker that retries after a crash or a failed
    /// save passes a key derived from its own row (e.g. "mail-new-{mailId}") so the retry returns the notification
    /// it already created instead of sending the same toast again.
    /// </summary>
    Task<NotificationEnqueueResult> PublishInternalAsync(
        string clientSlug,
        string eventType,
        string title,
        string message,
        NotificationTarget target,
        string idempotencyKey,
        string priority = "normal",
        string? targetUrl = null,
        CancellationToken ct = default)
        => PublishInternalAsync(clientSlug, eventType, title, message, target, priority, targetUrl, ct);

    /// Same as the overloads above, recording who caused the notification (<paramref name="actorUserId"/>: the mail
    /// sender, the person who commented/mentioned/assigned, the meeting organiser). Null key = a fresh one. The
    /// default implementation drops the actor (test fakes); NotificationGatewayService stores it.
    Task<NotificationEnqueueResult> PublishInternalAsync(
        string clientSlug,
        string eventType,
        string title,
        string message,
        NotificationTarget target,
        Guid? actorUserId,
        string? idempotencyKey,
        string priority = "normal",
        string? targetUrl = null,
        CancellationToken ct = default)
        => idempotencyKey is null
            ? PublishInternalAsync(clientSlug, eventType, title, message, target, priority, targetUrl, ct)
            : PublishInternalAsync(clientSlug, eventType, title, message, target, idempotencyKey, priority, targetUrl, ct);

    /// Same, with tags, a target key or a needed action (<see cref="NotificationMeta"/>). The default implementation drops
    /// the meta (test fakes); NotificationGatewayService stores it.
    Task<NotificationEnqueueResult> PublishInternalAsync(
        string clientSlug,
        string eventType,
        string title,
        string message,
        NotificationTarget target,
        NotificationMeta meta,
        Guid? actorUserId = null,
        string? idempotencyKey = null,
        string priority = "normal",
        string? targetUrl = null,
        CancellationToken ct = default)
        => PublishInternalAsync(clientSlug, eventType, title, message, target, actorUserId, idempotencyKey, priority, targetUrl, ct);
}
