using IPop.Infrastructure.Chat;
using MailKit.Net.Smtp;

namespace IPop.Infrastructure.Email;

public enum SmtpOutcome { Temporary, Permanent, Ambiguous }

/// The message may already be with the server (the connection broke or timed out after the body was sent), so it
/// must not be sent again automatically.
public sealed class AmbiguousSendException(Exception inner) : Exception("SMTP result unknown after the message was sent", inner);

/// The conversation ended (timeout, shutdown, network) before the message body was handed to the server, so nothing
/// can have been accepted and a retry is safe.
public sealed class NotHandedOverException(Exception inner) : Exception("SMTP attempt ended before the message was sent", inner);

/// SMTP is not configured: nothing was sent, and the mail must stay queued until an admin sets a server.
public sealed class NotConfiguredException : Exception;

/// The outbox deadline passed before SMTP handoff began.
internal sealed class EmailExpiredBeforeSendException : Exception;

public static class SmtpFailure
{
    /// 4xx and connect/auth/config problems wait and retry (an admin can fix a password or a host); other 5xx are final.
    public static SmtpOutcome Classify(Exception ex) => ex switch
    {
        AmbiguousSendException => SmtpOutcome.Ambiguous,
        SmtpCommandException { StatusCode: var s } when (int)s is 530 or 534 or 535 or 538 => SmtpOutcome.Temporary,
        SmtpCommandException { StatusCode: var s } when (int)s >= 500 => SmtpOutcome.Permanent,
        _ => SmtpOutcome.Temporary,
    };

    /// A problem of the server or the login rather than of one mail: trying the next row would fail the same way, so the
    /// batch stops (and an unconfigured server uses up no attempts).
    public static bool IsServerWide(Exception ex) => ex is NotConfiguredException or MailKit.Security.AuthenticationException
        or NotHandedOverException || ex is SmtpCommandException { StatusCode: var s } && (int)s is 530 or 534 or 535 or 538;

    /// Short safe reason for LastError and logs: the status code only, never an address, a body or the server text.
    public static string Reason(Exception ex) => ex switch
    {
        AmbiguousSendException => "ambiguous-after-send",
        NotHandedOverException { InnerException: OperationCanceledException or TimeoutException } => "smtp-timeout",
        NotHandedOverException => "smtp-error",
        SmtpCommandException c => $"smtp-{(int)c.StatusCode}",
        MailKit.Security.AuthenticationException => "smtp-auth",
        NotConfiguredException => "smtp-not-configured",
        OperationCanceledException or TimeoutException => "smtp-timeout",
        _ => "smtp-error",
    };

    /// Log detail next to the reason: the exception type and the server's status names, never its text (it quotes the address).
    public static string LogText(Exception ex) => ex switch
    {
        NotHandedOverException { InnerException: { } inner } => LogText(inner),
        AmbiguousSendException { InnerException: { } inner } => LogText(inner),
        SmtpCommandException c => $"SmtpCommandException ({c.StatusCode}, {c.ErrorCode})",
        _ => ChatLogText.Failure(ex),
    };
}
