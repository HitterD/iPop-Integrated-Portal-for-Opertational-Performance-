namespace IPop.Application.Email;

public record EmailMessage(IReadOnlyList<string> To, string Subject, string HtmlBody, string? TextBody = null)
{
    // Optional deadline carried from the outbox into the transport so setup cannot hide expiry.
    public DateTime? ExpiresAt { get; init; }
}

/// Optional delivery rules for a queued mail. ExpiresAt: never sent after that moment (password-reset links).
/// SupersedeKey: a newer mail with the same key replaces older ones that have not started sending.
public record EmailDelivery(DateTime? ExpiresAt = null, string? SupersedeKey = null);

/// Transport only — callers enqueue through IEmailQueue so a slow SMTP never blocks a request.
public interface IEmailSender
{
    Task SendAsync(EmailMessage msg, CancellationToken ct = default);
}

public interface IEmailQueue
{
    Task EnqueueAsync(EmailMessage msg, CancellationToken ct = default, EmailDelivery? delivery = null);
}
