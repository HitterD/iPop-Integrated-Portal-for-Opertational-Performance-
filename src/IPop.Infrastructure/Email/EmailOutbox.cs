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
        // The older link is replaced only if the new one is stored: both writes commit together or not at all.
        await using var tx = delivery?.SupersedeKey is null || db.Database.CurrentTransaction is not null ? null : await db.Database.BeginTransactionAsync(ct);
        if (delivery?.SupersedeKey is { } key)
        {
            // Leave in-flight lease/outcome intact, but close the retry window if SMTP later rejects the old mail.
            // One conditional update covers both states, even when the worker changes state while enqueue waits.
            await db.EmailOutbox.Where(m => m.SupersedeKey == key && m.SentAt == null && m.FailureKind == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.FailureKind, m => m.SendStartedAt == null ? EmailOutboxMessage.FailureSuperseded : m.FailureKind)
                    .SetProperty(m => m.LastError, m => m.SendStartedAt == null ? "superseded" : m.LastError)
                    .SetProperty(m => m.Attempts, m => m.SendStartedAt == null ? EmailOutboxMessage.MaxAttempts : m.Attempts)
                    .SetProperty(m => m.ClaimedUntil, m => m.SendStartedAt == null ? null : m.ClaimedUntil)
                    .SetProperty(m => m.ExpiresAt, m => m.SendStartedAt != null && (m.ExpiresAt == null || m.ExpiresAt > now) ? now : m.ExpiresAt), ct);
        }
        db.EmailOutbox.Add(new EmailOutboxMessage
        {
            Id = Guid.NewGuid(), ToJson = JsonSerializer.Serialize(msg.To), Subject = msg.Subject,
            HtmlBody = msg.HtmlBody, TextBody = msg.TextBody, NextAttemptAt = now, CreatedAt = now,
            ExpiresAt = delivery?.ExpiresAt, SupersedeKey = delivery?.SupersedeKey,
        });
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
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

    private async Task Finish(Guid id, DateTime sendLease, string? kind, string reason, int attempts, DateTime now)
    {
        var temporary = kind is null;
        var next = now + Backoff(attempts);
        await db.EmailOutbox.Where(x => x.Id == id && x.SentAt == null && x.FailureKind == null && x.ClaimedUntil == sendLease)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastError, reason).SetProperty(x => x.FailureKind, kind)
                .SetProperty(x => x.NextAttemptAt, x => temporary ? next : x.NextAttemptAt)
                .SetProperty(x => x.Attempts, x => temporary ? x.Attempts : EmailOutboxMessage.MaxAttempts)
                .SetProperty(x => x.SendStartedAt, x => temporary ? (DateTime?)null : x.SendStartedAt)
                .SetProperty(x => x.ClaimedUntil, (DateTime?)null), CancellationToken.None);
    }

    /// Provably nothing was handed over: free the row for the next worker (attempts as before; a reason may be recorded).
    private Task GiveBack(Guid id, DateTime sendLease, int attempts, string? reason = null) =>
        db.EmailOutbox.Where(x => x.Id == id && x.SentAt == null && x.FailureKind == null && x.ClaimedUntil == sendLease)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.SendStartedAt, (DateTime?)null).SetProperty(x => x.Attempts, attempts)
                .SetProperty(x => x.LastError, x => reason ?? x.LastError).SetProperty(x => x.ClaimedUntil, (DateTime?)null), CancellationToken.None);

    /// Takes up to max due rows, oldest first. Each claim is one conditional UPDATE; the lease is the owner token.
    public async Task<List<EmailOutboxMessage>> ClaimDueAsync(DateTime now, int max, CancellationToken ct = default)
    {
        var lease = Ms(now.AddSeconds(_o.LeaseSeconds));
        var eligible = Unsent().Where(m => m.Attempts < EmailOutboxMessage.MaxAttempts && m.NextAttemptAt <= now
            && m.SendStartedAt == null && (m.ClaimedUntil == null || m.ClaimedUntil <= now));
        var ids = await eligible.OrderBy(m => m.CreatedAt).Select(m => m.Id).Take(max).ToListAsync(ct);
        var won = new List<Guid>();
        foreach (var id in ids)
        {
            var n = await eligible.Where(m => m.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.ClaimedUntil, lease), ct);
            if (n == 1) won.Add(id);
        }
        return won.Count == 0 ? [] : await Unsent().AsNoTracking()
            .Where(m => won.Contains(m.Id) && m.ClaimedUntil == lease && m.SendStartedAt == null)
            .OrderBy(m => m.CreatedAt).ToListAsync(ct);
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
                // Stop before each new handoff; after acceptance, persist without the shutdown token.
                if (ct.IsCancellationRequested) break;
                if (pacer is not null) await pacer.WaitTurnAsync(ct);
                if (ct.IsCancellationRequested) break;
                // Only the claim owner can start. Renew the lease after waiting for the pacer, and cap the send at half of it.
                var attempts = m.Attempts + 1;
                var sendStart = DateTime.UtcNow;
                var sendLease = Ms(sendStart.AddSeconds(_o.LeaseSeconds));
                // A reset link that expired while this row waited (pacer, earlier rows) is not sent: expiry is re-read at the
                // real send time, and the in-flight write refuses an expired row.
                var claimed = Unsent().Where(x => x.Id == m.Id && x.SendStartedAt == null && x.ClaimedUntil == lease);
                var started = await claimed.Where(x => x.Attempts == m.Attempts && x.Attempts < EmailOutboxMessage.MaxAttempts
                        && x.NextAttemptAt <= now && (x.ExpiresAt == null || x.ExpiresAt > sendStart))
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.SendStartedAt, sendStart).SetProperty(x => x.Attempts, attempts)
                        .SetProperty(x => x.ClaimedUntil, sendLease), CancellationToken.None);
                if (started != 1)
                {
                    // Finalize only an expired row we still own. The finally block releases other unused claims.
                    await claimed.Where(x => x.ExpiresAt != null && x.ExpiresAt <= sendStart)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.FailureKind, EmailOutboxMessage.FailureExpired).SetProperty(x => x.LastError, "expired")
                            .SetProperty(x => x.Attempts, EmailOutboxMessage.MaxAttempts).SetProperty(x => x.ClaimedUntil, (DateTime?)null), CancellationToken.None);
                    continue;
                }
                pending.Remove(m.Id);
                handled++;
                string[] to;
                try { to = JsonSerializer.Deserialize<string[]>(m.ToJson) ?? []; }
                catch (JsonException) { to = []; }
                if (to.Length == 0 || to.Any(a => string.IsNullOrWhiteSpace(a) || !MimeKit.MailboxAddress.TryParse(a, out _)))
                {
                    // Nothing can be addressed: final, and the server is never contacted.
                    await Finish(m.Id, sendLease, EmailOutboxMessage.FailurePermanent, "bad-recipient", attempts, now);
                    continue;
                }
                try
                {
                    using var cap = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cap.CancelAfter(TimeSpan.FromSeconds(_o.LeaseSeconds / 2.0));
                    await sender.SendAsync(new EmailMessage(to, m.Subject, m.HtmlBody, m.TextBody) { ExpiresAt = m.ExpiresAt }, cap.Token);
                }
                catch (Exception ex) when (ct.IsCancellationRequested && ex is OperationCanceledException or NotHandedOverException { InnerException: OperationCanceledException })
                {
                    // Only a proven pre-handoff cancellation can release this in-flight row for a retry.
                    if (ex is NotHandedOverException) await GiveBack(m.Id, sendLease, m.Attempts);
                    break;
                }
                catch (EmailExpiredBeforeSendException)
                {
                    await Finish(m.Id, sendLease, EmailOutboxMessage.FailureExpired, "expired", attempts, now);
                    continue;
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
                    try
                    {
                        if (ex is NotConfiguredException) await GiveBack(m.Id, sendLease, m.Attempts, reason);
                        else await Finish(m.Id, sendLease, kind, reason, attempts, now);
                    }
                    catch (Exception dbEx)
                    {
                        log.LogError("Email {Id} outcome persistence not confirmed ({Error})", m.Id, dbEx.GetType().Name);
                        handled = 0;
                        break;
                    }
                    log.LogWarning("Email {Id} attempt {Attempt} {Outcome} ({Reason}): {Error}", m.Id, attempts, outcome, reason, SmtpFailure.LogText(ex));
                    if (outcome == SmtpOutcome.Temporary) failure ??= ex;
                    if (SmtpFailure.IsServerWide(ex))
                    {
                        handled = 0; // idle before another batch; other rows keep their attempt budgets
                        break;
                    }
                    continue;
                }

                // SMTP accepted the mail. The database write must never be interpreted as a transport failure.
                // If its result is unknown, do not clear the in-flight marker or schedule a retry; recovery fences it.
                try
                {
                    var sentAt = DateTime.UtcNow;
                    var recorded = await Unsent().Where(x => x.Id == m.Id && x.SendStartedAt != null && x.ClaimedUntil == sendLease)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.SentAt, sentAt).SetProperty(x => x.LastError, (string?)null)
                            .SetProperty(x => x.ClaimedUntil, (DateTime?)null), CancellationToken.None);
                    if (recorded == 0) log.LogWarning("Email {Id} accepted but no longer owns its in-flight row", m.Id);
                }
                catch (Exception ex)
                {
                    log.LogError("Email {Id} accepted; sent persistence not confirmed ({Error})", m.Id, ex.GetType().Name);
                    handled = 0;
                    break;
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
