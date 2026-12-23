namespace IPop.Core.Entities;

/// <summary>
/// One recipient's copy of a <see cref="NotificationRequest"/>. The per-recipient lifecycle:
/// Queued -> Processing -> Delivered -> Read -> Acknowledged, or -> Failed (dead-lettered).
/// Retry counters follow the outbox pattern (stub: delivery is processed in-line, but the
/// columns and state machine exist so the async worker can take over).
/// </summary>
public class NotificationDelivery
{
    public Guid Id { get; set; }
    public Guid RequestId { get; set; }
    public Guid UserId { get; set; }

    /// "queued" | "processing" | "delivered" | "read" | "acknowledged" | "failed"
    public required string Status { get; set; }

    /// Channel chosen by the stub router: "signalr" (user online) or "push" (FCM, offline) —
    /// decision stub, not a real send.
    public string? Channel { get; set; }

    public int AttemptCount { get; set; }
    public DateTime? LastAttemptAt { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    public string? LastError { get; set; }

    public DateTime? DeliveredAt { get; set; }
    public DateTime? ReadAt { get; set; }
    public DateTime? AcknowledgedAt { get; set; }
    public DateTime? SnoozedUntil { get; set; }

    /// What it is about ("ticket:{id}"): same key = one row in the list. Null = on its own (also rows from before this column).
    public string? TargetKey { get; set; }
    /// "urgent" | "sign" | "kpi" | "info" | null, for this person.
    public string? Level { get; set; }
    /// What it waits for (NotificationNeed). Open while NeedsResolvedAt and DoneAt are null and NeedsUntil has not passed;
    /// reading it changes nothing.
    public string? Needs { get; set; }
    public DateTime? NeedsUntil { get; set; }
    public DateTime? NeedsResolvedAt { get; set; }
    /// Put away with Done. Status and ReadAt stay as they were, so Undo only clears this.
    public DateTime? DoneAt { get; set; }
    /// Why there was no pop-up: "info" | "important_only" | "quiet_hours" | "busy" | "muted" | "silent" | null.
    public string? QuietReason { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public NotificationRequest Request { get; set; } = default!;
    public User User { get; set; } = default!;
}
