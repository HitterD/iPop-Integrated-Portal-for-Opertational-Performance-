namespace IPop.Core.Entities;

/// Queued outgoing email (v6 foundation spec §5). The worker retries temporary failures until MaxAttempts,
/// leaving LastError (a status code, never an address or body) visible for failed sends.
public class EmailOutboxMessage
{
    /// 1, 2, 4 … capped at 15 min between tries: ~40 min of retries in total. Only password-reset links use the
    /// outbox and they expire after 30 min, so an SMTP outage of up to half an hour (a rotated password, a mail
    /// server restart) no longer loses the mail; it used to give up after 3 tries / ~6 minutes.
    public const int MaxAttempts = 8;

    /// FailureKind values. A row with a FailureKind is final: it is never sent automatically.
    public const string FailurePermanent = "permanent";   // server refused for good (5xx)
    public const string FailureAmbiguous = "ambiguous";   // the server may have accepted it; resending could duplicate
    public const string FailureExpired = "expired";       // ExpiresAt passed before it went out
    public const string FailureSuperseded = "superseded"; // a newer mail with the same SupersedeKey replaced it

    public Guid Id { get; set; }
    public required string ToJson { get; set; }
    public required string Subject { get; set; }
    public required string HtmlBody { get; set; }
    public string? TextBody { get; set; }
    public int Attempts { get; set; }
    public DateTime NextAttemptAt { get; set; }
    public DateTime? SentAt { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedAt { get; set; }

    /// Lease of the worker that claimed this row (also its owner token). Null or past = free to claim.
    public DateTime? ClaimedUntil { get; set; }
    /// Set just before the SMTP conversation starts. A lease that ends with this set and no result cannot prove the
    /// mail was not sent, so recovery marks it ambiguous instead of sending again.
    public DateTime? SendStartedAt { get; set; }
    public string? FailureKind { get; set; }
    /// Not sent after this moment (password-reset links).
    public DateTime? ExpiresAt { get; set; }
    /// Only the newest unsent row per key goes out (a new reset request replaces the older link).
    public string? SupersedeKey { get; set; }
}
