using IPop.Application.Email;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace IPop.Infrastructure.Email;

/// Sends with the settings saved in Admin › Email, falling back to appsettings "Smtp".
/// With no host configured anywhere (dev) mail is only logged.
public sealed class SmtpEmailSender(SmtpSettingsStore store, ILogger<SmtpEmailSender> log) : IEmailSender
{
    public async Task SendAsync(EmailMessage msg, CancellationToken ct = default)
    {
        var (opt, _) = await store.EffectiveAsync(ct);
        if (!opt.IsConfigured)
        {
            // Never report success without a server: the outbox keeps the mail until an admin configures SMTP.
            log.LogInformation("Email not sent, SMTP not configured ({Count} recipient(s))", msg.To.Count);
            throw new NotConfiguredException();
        }
        await SendWithAsync(opt, msg, ct);
    }

    public static async Task SendWithAsync(SmtpOptions opt, EmailMessage msg, CancellationToken ct)
    {
        var mime = new MimeMessage();
        mime.From.Add(new MailboxAddress(opt.FromName, opt.From));
        foreach (var to in msg.To) mime.To.Add(MailboxAddress.Parse(to));
        mime.Subject = msg.Subject;
        mime.Body = new BodyBuilder { HtmlBody = msg.HtmlBody, TextBody = msg.TextBody }.ToMessageBody();

        using var client = new SmtpClient { Timeout = 20_000 };
        if (opt.AllowSelfSignedCert) client.ServerCertificateValidationCallback = (_, _, _, _) => true;
        var security = opt.UsesImplicitTls ? SecureSocketOptions.SslOnConnect
            : opt.UseStartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.Auto;
        // Connect and sign-in happen before the body is handed over: a timeout or cancel here cannot have delivered anything.
        try
        {
            await client.ConnectAsync(opt.Host!, opt.Port, security, ct);
            if (!string.IsNullOrEmpty(opt.User))
                await client.AuthenticateAsync(opt.User, opt.Password ?? "", ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or System.IO.IOException or System.Net.Sockets.SocketException)
        {
            throw new NotHandedOverException(ex);
        }
        if (msg.ExpiresAt is { } expiresAt && expiresAt <= DateTime.UtcNow)
            throw new EmailExpiredBeforeSendException();

        // From here the message may reach the server. A reply (SmtpCommandException) is a clear answer; anything else
        // (reset, timeout) leaves it unknown, so the outbox must not send it again by itself.
        try { await client.SendAsync(mime, ct); }
        catch (SmtpCommandException) { throw; }
        catch (Exception ex) { throw new AmbiguousSendException(ex); }
        try { await client.DisconnectAsync(true, ct); } catch (Exception) { /* accepted already; a failed QUIT changes nothing */ }
    }
}
