using IPop.Application.Email;
using IPop.Core.Entities;
using IPop.Infrastructure.Dashboard;
using IPop.Infrastructure.Email;
using MailKit.Net.Smtp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Findings from the final review of the SMTP outbox recovery: lease fencing at send start, a total send cap, rows the
/// previous version must not pick up after a rollback, and the two health views not reporting normal outcomes as failures.
public class EmailOutboxReviewTests
{
    private sealed class ScriptedSender(Func<EmailMessage, CancellationToken, Task> send) : IEmailSender
    {
        public Task SendAsync(EmailMessage msg, CancellationToken ct = default) => send(msg, ct);
    }

    private static EmailOutboxProcessor Processor(IPop.Infrastructure.Persistence.IPopDbContext db, IEmailSender s, EmailOutboxOptions? o = null) =>
        new(db, s, NullLogger<EmailOutboxProcessor>.Instance, null, o ?? new EmailOutboxOptions());

    private static async Task<Guid> Enqueue(TestDb t, EmailDelivery? d = null)
    {
        await new DbEmailQueue(t.Db).EnqueueAsync(new EmailMessage(["a@t.co"], "Hi", "<p>x</p>"), default, d);
        return (await t.Verify().EmailOutbox.OrderByDescending(m => m.CreatedAt).FirstAsync()).Id;
    }

    [Fact]
    public async Task A_send_that_starts_after_its_claim_lease_ran_out_gets_a_fresh_lease_so_nobody_marks_it_ambiguous_mid_send()
    {
        using var t = new TestDb();
        var id = await Enqueue(t);
        // The batch was claimed ten minutes ago on the processor's clock (a long pacer wait before this row's turn).
        var stale = DateTime.UtcNow.AddMinutes(-10);
        await t.Db.EmailOutbox.Where(m => m.Id == id).ExecuteUpdateAsync(s => s.SetProperty(m => m.NextAttemptAt, stale.AddMinutes(-1)));
        DateTime? leaseSeenDuringSend = null;
        var sender = new ScriptedSender(async (_, _) =>
            leaseSeenDuringSend = (await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id)).ClaimedUntil);

        await Processor(t.Verify(), sender).ProcessDueAsync(stale);

        Assert.NotNull(leaseSeenDuringSend);
        Assert.True(leaseSeenDuringSend > DateTime.UtcNow, "lease must cover the send, measured from when it really started");
    }

    [Fact]
    public async Task One_send_is_cut_off_before_its_lease_can_end()
    {
        using var t = new TestDb();
        var id = await Enqueue(t);
        var o = new EmailOutboxOptions { LeaseSeconds = 2 };                   // the processor caps one send at half the lease
        var sender = new ScriptedSender((_, ct) => Task.Delay(TimeSpan.FromSeconds(30), ct));
        var sw = System.Diagnostics.Stopwatch.StartNew();

        await Processor(t.Db, sender, o).ProcessDueAsync(DateTime.UtcNow.AddSeconds(5));

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);
        Assert.Null(row.SentAt);
        Assert.Equal("smtp-timeout", row.LastError);
    }

    [Theory]
    [InlineData("permanent")] [InlineData("ambiguous")] [InlineData("expired")] [InlineData("superseded")]
    public async Task Final_rows_are_out_of_reach_of_the_previous_worker_after_a_rollback(string kind)
    {
        using var t = new TestDb();
        var id = await Enqueue(t, kind is "expired" or "superseded" ? new EmailDelivery(DateTime.UtcNow.AddSeconds(1), "k") : null);
        IEmailSender sender = kind switch
        {
            "permanent" => new ScriptedSender((_, _) => throw new SmtpCommandException(SmtpErrorCode.UnexpectedStatusCode, (SmtpStatusCode)550, "x")),
            "ambiguous" => new ScriptedSender((_, _) => throw new AmbiguousSendException(new IOException())),
            _ => new ScriptedSender((_, _) => Task.CompletedTask),
        };
        if (kind == "superseded") await Enqueue(t, new EmailDelivery(DateTime.UtcNow.AddHours(1), "k"));   // replaces the first
        var now = kind == "expired" ? DateTime.UtcNow.AddMinutes(31) : DateTime.UtcNow.AddSeconds(5);

        await Processor(t.Db, sender).ProcessDueAsync(now);

        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);
        Assert.Equal(kind, row.FailureKind);
        // The previous version has no FailureKind: its query is SentAt == null && Attempts < MaxAttempts && NextAttemptAt <= now.
        Assert.True(row.Attempts >= EmailOutboxMessage.MaxAttempts, "an old worker would pick this row up and send it");
    }

    [Fact]
    public async Task A_lease_lost_mid_send_that_recovery_marks_ambiguous_is_also_out_of_reach_of_the_previous_worker()
    {
        using var t = new TestDb();
        var id = await Enqueue(t);
        await t.Db.EmailOutbox.Where(m => m.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.SendStartedAt, DateTime.UtcNow.AddMinutes(-9)).SetProperty(m => m.ClaimedUntil, DateTime.UtcNow.AddMinutes(-8)).SetProperty(m => m.Attempts, 1));

        await Processor(t.Verify(), new ScriptedSender((_, _) => Task.CompletedTask)).ProcessDueAsync(DateTime.UtcNow);

        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);
        Assert.Equal(EmailOutboxMessage.FailureAmbiguous, row.FailureKind);
        Assert.True(row.Attempts >= EmailOutboxMessage.MaxAttempts);
    }

    [Fact]
    public async Task Dashboard_mail_status_counts_failing_mails_but_not_expired_or_superseded_ones()
    {
        using var t = new TestDb();
        var admin = t.AddAdmin("OUTBOX_ADM");
        void Row(string? kind, string error) => t.Db.EmailOutbox.Add(new EmailOutboxMessage
        {
            Id = Guid.NewGuid(), ToJson = "[]", Subject = "s", HtmlBody = "b", FailureKind = kind, LastError = error,
            Attempts = 1, NextAttemptAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow,
        });
        Row(null, "smtp-451"); Row("permanent", "smtp-550"); Row("ambiguous", "ambiguous-after-send");
        Row("expired", "expired"); Row("superseded", "superseded");
        await t.Db.SaveChangesAsync();

        var dto = await new DashboardService(t.Verify()).GetAsync(admin.Id);

        var mail = Assert.Single(dto!.Status, s => s.Label == "Mail");
        Assert.Equal("3 email(s) retrying", mail.Note);
    }

    [Fact]
    public async Task Admin_email_health_does_not_report_a_superseded_or_expired_mail_as_the_last_failure()
    {
        using var t = new TestDb();
        foreach (var kind in new[] { "superseded", "expired" })
            t.Db.EmailOutbox.Add(new EmailOutboxMessage
            {
                Id = Guid.NewGuid(), ToJson = "[]", Subject = "s", HtmlBody = "b", FailureKind = kind, LastError = kind,
                Attempts = 8, NextAttemptAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow,
            });
        await t.Db.SaveChangesAsync();

        var health = await IPop.Api.Endpoints.EmailSettingsEndpoints.HealthAsync(t.Verify(), default);

        Assert.Null(health.LastFailedAt);
        Assert.Equal(0, health.Stuck);
    }
}
