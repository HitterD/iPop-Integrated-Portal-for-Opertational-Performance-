using IPop.Application.Email;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Email;

/// Dev transport when Smtp:Host is empty. Logs the recipient count only: addresses and subjects
/// are personal, and bodies can carry reset tokens.
public sealed class LogEmailSender(ILogger<LogEmailSender> log) : IEmailSender
{
    public Task SendAsync(EmailMessage msg, CancellationToken ct = default)
    {
        log.LogInformation("Email not sent, SMTP not configured ({Count} recipient(s))", msg.To.Count);
        return Task.CompletedTask;
    }
}
