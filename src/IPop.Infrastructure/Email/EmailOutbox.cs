using System.Text.Json;
using IPop.Application.Email;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Email;

public sealed class DbEmailQueue(IPopDbContext db) : IEmailQueue
{
    public async Task EnqueueAsync(EmailMessage msg, CancellationToken ct = default, EmailDelivery? delivery = null)
    {
        var now = DateTime.UtcNow;
        if (delivery?.SupersedeKey is { } key)
            await db.EmailOutbox.Where(m => m.SupersedeKey == key && m.SentAt == null && m.FailureKind == null && m.SendStartedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.FailureKind, EmailOutboxMessage.FailureSuperseded)
                    .SetProperty(m => m.LastError, "superseded").SetProperty(m => m.Attempts, EmailOutboxMessage.MaxAttempts)
                    .SetProperty(m => m.ClaimedUntil, (DateTime?)null), ct);
        db.EmailOutbox.Add(new EmailOutboxMessage
        {
            Id = Guid.NewGuid(), ToJson = JsonSerializer.Serialize(msg.To), Subject = msg.Subject,
            HtmlBody = msg.HtmlBody, TextBody = msg.TextBody, NextAttemptAt = now, CreatedAt = now,
            ExpiresAt = delivery?.ExpiresAt, SupersedeKey = delivery?.SupersedeKey,
        });
        await db.SaveChangesAsync(ct);
    }
}

/// Drains the outbox. A row is claimed atomically (one conditional UPDATE wins, so competing workers never take the
/// same row) and marked in-flight just before the SMTP conversation. Outcomes: sent; temporary (retry after 1, 2, 4,
/// 8, 15 minutes up to MaxAttempts); permanent (final, reason kept); ambiguous (the server may have it: final, never
/// resent); expired and superseded (never sent). A lease that ends while in-flight cannot prove "not sent", so
/// recovery marks it ambiguous.
public sealed class EmailOutboxProcessor(IPopDbContext db, IEmailSender sender, ILogger<EmailOutboxProcessor> log,
    EmailFailureAlerts? alerts = null, EmailOutboxOptions? options = null, EmailSendPacer? pacer = null)
{
    private readonly EmailOutboxOptions _o = options ?? new EmailOutboxOptions();

    internal static TimeSpan Backoff(int attempts) =>
        TimeSpan.FromMinutes(Math.Min(15, Math.Pow(2, Math.Max(0, attempts - 1))));

    // Whole milliseconds: the lease value is the owner token and must survive a round trip through the database.
    private static DateTime Ms(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    private IQueryable<EmailOutboxMessage> Unsent() => db.EmailOutbox.Where(m => m.SentAt == null && m.FailureKind == null);

    /// Before claiming: a lease that ended while sending => ambiguous; past ExpiresAt and never started => expired.
    internal async Task RecoverAsync(DateTime now, CancellationToken ct)
    {
        await Unsent().Where(m => m.SendStartedAt != null && m.ClaimedUntil != null && m.ClaimedUntil <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.FailureKind, EmailOutboxMessage.FailureAmbiguous)
                .SetProperty(m => m.LastError, "lease-expired-after-send-start").SetProperty(m => m.Attempts, EmailOutboxMessage.MaxAttempts)
                .SetProperty(m => m.ClaimedUntil, (DateTime?)null), ct);
        await Unsent().Where(m => m.ExpiresAt != null && m.ExpiresAt <= now && m.SendStartedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.FailureKind, EmailOutboxMessage.FailureExpired)
                .SetProperty(m => m.LastError, "expired").SetProperty(m => m.Attempts, EmailOutboxMessage.MaxAttempts)
                .SetProperty(m => m.ClaimedUntil, (DateTime?)null), ct);
    }

    /// Takes up to max due rows, oldest first. Each claim is one conditional UPDATE; the lease is the owner token.
    public async Task<List<EmailOutboxMessage>> ClaimDueAsync(DateTime now, int max, CancellationToken ct = default)
    {
        var lease = Ms(now.AddSeconds(_o.LeaseSeconds));
        var ids = await Unsent().Where(m => m.Attempts < EmailOutboxMessage.MaxAttempts && m.NextAttemptAt <= now
                && m.SendStartedAt == null && (m.ClaimedUntil == null || m.ClaimedUntil <= now))
            .OrderBy(m => m.CreatedAt).Select(m => m.Id).Take(max).ToListAsync(ct);
        var won = new List<Guid>();
        foreach (var id in ids)
        {
            var n = await Unsent().Where(m => m.Id == id && m.SendStartedAt == null && (m.ClaimedUntil == null || m.ClaimedUntil <= now))
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.ClaimedUntil, lease), ct);
            if (n == 1) won.Add(id);
        }
        return won.Count == 0 ? [] : await db.EmailOutbox.AsNoTracking().Where(m => won.Contains(m.Id)).OrderBy(m => m.CreatedAt).ToListAsync(ct);
    }

    public async Task<int> ProcessDueAsync(DateTime now, CancellationToken ct = default)
    {
        await RecoverAsync(now, ct);
        var due = await ClaimDueAsync(now, _o.BatchSize, ct);
        var lease = Ms(now.AddSeconds(_o.LeaseSeconds));
        var pending = due.Select(m => m.Id).ToHashSet();
        var handled = 0;
        Exception? failure = null;
        try
        {
            foreach (var m in due)
            {
                // Stop between mails, never between "sent" and "recorded as sent".
                if (ct.IsCancellationRequested) break;
                if (pacer is not null) await pacer.WaitTurnAsync(ct);
                // In-flight marker, only if this worker still owns the claim lease. Lost the row => skip it. The lease is
                // renewed from the moment the send really starts (a pacer wait may have used up the claim lease), and one
                // send is capped at half of it, so recovery can never mark a send ambiguous while it is still running.
                var attempts = m.Attempts + 1;
                var sendStart = DateTime.UtcNow;
                var sendLease = Ms(sendStart.AddSeconds(_o.LeaseSeconds));
                var started = await db.EmailOutbox.Where(x => x.Id == m.Id && x.SendStartedAt == null && x.ClaimedUntil == lease && x.FailureKind == null && x.SentAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.SendStartedAt, sendStart).SetProperty(x => x.Attempts, attempts)
                        .SetProperty(x => x.ClaimedUntil, sendLease), CancellationToken.None);
                pending.Remove(m.Id);
                if (started != 1) continue;
                handled++;
                try
                {
                    var to = JsonSerializer.Deserialize<string[]>(m.ToJson) ?? [];
                    using var cap = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cap.CancelAfter(TimeSpan.FromSeconds(_o.LeaseSeconds / 2.0));
                    await sender.SendAsync(new EmailMessage(to, m.Subject, m.HtmlBody, m.TextBody), cap.Token);
                    await db.EmailOutbox.Where(x => x.Id == m.Id && x.SentAt == null).ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.SentAt, now).SetProperty(x => x.LastError, (string?)null)
                        .SetProperty(x => x.FailureKind, (string?)null).SetProperty(x => x.ClaimedUntil, (DateTime?)null), CancellationToken.None);
                }
                catch (Exception ex) when (ct.IsCancellationRequested && ex is OperationCanceledException or NotHandedOverException { InnerException: OperationCanceledException })
                {
                    // Shut down mid-send. Provably before the hand-over (no body sent): give the row back for the next worker.
                    // Otherwise it stays in-flight on purpose; when the lease ends recovery marks it ambiguous.
                    if (ex is NotHandedOverException)
                        await db.EmailOutbox.Where(x => x.Id == m.Id && x.SentAt == null && x.FailureKind == null && x.ClaimedUntil == sendLease)
                            .ExecuteUpdateAsync(s => s.SetProperty(x => x.SendStartedAt, (DateTime?)null).SetProperty(x => x.Attempts, m.Attempts)
                                .SetProperty(x => x.ClaimedUntil, (DateTime?)null), CancellationToken.None);
                    break;
                }
                catch (Exception ex)
                {
                    var outcome = SmtpFailure.Classify(ex);
                    var reason = SmtpFailure.Reason(ex);
                    var kind = outcome switch
                    {
                        SmtpOutcome.Permanent => EmailOutboxMessage.FailurePermanent,
                        SmtpOutcome.Ambiguous => EmailOutboxMessage.FailureAmbiguous,
                        _ => null,
                    };
                    var temporary = outcome == SmtpOutcome.Temporary;
                    var next = now + Backoff(attempts);
                    await db.EmailOutbox.Where(x => x.Id == m.Id && x.SentAt == null && x.FailureKind == null && x.ClaimedUntil == sendLease)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastError, reason).SetProperty(x => x.FailureKind, kind)
                            .SetProperty(x => x.NextAttemptAt, x => temporary ? next : x.NextAttemptAt)
                            .SetProperty(x => x.Attempts, x => temporary ? x.Attempts : EmailOutboxMessage.MaxAttempts)
                            .SetProperty(x => x.SendStartedAt, x => temporary ? (DateTime?)null : x.SendStartedAt)
                            .SetProperty(x => x.ClaimedUntil, (DateTime?)null), CancellationToken.None);
                    // Status only: never the address, the body or the server's text.
                    log.LogWarning("Email {Id} attempt {Attempt} {Outcome} ({Reason})", m.Id, attempts, outcome, reason);
                    if (temporary) failure ??= ex;
                }
            }
        }
        finally
        {
            // Rows claimed but never started (shutdown): hand them back untouched.
            var left = pending.ToList();
            if (left.Count > 0)
                await db.EmailOutbox.Where(x => left.Contains(x.Id) && x.SendStartedAt == null && x.SentAt == null && x.ClaimedUntil == lease)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.ClaimedUntil, (DateTime?)null), CancellationToken.None);
        }
        if (failure is not null && alerts is not null) await alerts.ReportAsync(failure, now, ct);
        return handled;
    }
}

public sealed class EmailOutboxWorker(IServiceScopeFactory scopes, ILogger<EmailOutboxWorker> log, EmailOutboxOptions options) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, options.Concurrency).Select(_ => LoopAsync(stoppingToken)));

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var handled = 0;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                handled = await scope.ServiceProvider.GetRequiredService<EmailOutboxProcessor>().ProcessDueAsync(DateTime.UtcNow, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                log.LogError("Email outbox tick failed ({Error})", ex.GetType().Name);
            }
            if (handled > 0) continue;   // backlog: keep draining, the pacer sets the rate
            try { await Task.Delay(TimeSpan.FromSeconds(options.IdleSeconds), ct); }
            catch (OperationCanceledException) { break; }
        }
    }
}
