using IPop.Application.Email;
using IPop.Core.Entities;
using IPop.Infrastructure.Email;
using MailKit.Net.Smtp;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Stage 1 of the SMTP outbox recovery: atomic claim, outcome classes, crash recovery, expiry. SQLite stands in for the
/// engine here; the competing-workers proof against real PostgreSQL is a lab scenario (see the benchmark report).
public class EmailOutboxRecoveryTests
{
    private sealed class ScriptedSender(Func<EmailMessage, Exception?> script) : IEmailSender
    {
        public int Calls;
        public Task SendAsync(EmailMessage msg, CancellationToken ct = default)
        {
            Calls++;
            if (script(msg) is { } ex) throw ex;
            return Task.CompletedTask;
        }
    }

    private static EmailOutboxProcessor Processor(IPop.Infrastructure.Persistence.IPopDbContext db, IEmailSender s,
        EmailOutboxOptions? o = null) => new(db, s, NullLogger<EmailOutboxProcessor>.Instance, null, o ?? new EmailOutboxOptions());

    private static async Task<Guid> Enqueue(TestDb t, string to = "a@t.co", EmailDelivery? d = null)
    {
        await new DbEmailQueue(t.Db).EnqueueAsync(new EmailMessage([to], "Hi", "<p>x</p>"), default, d);
        return (await t.Verify().EmailOutbox.OrderByDescending(m => m.CreatedAt).FirstAsync()).Id;
    }

    private static SmtpCommandException Reply(SmtpStatusCode code, string text) =>
        new(SmtpErrorCode.UnexpectedStatusCode, code, text);

    private static DateTime Now => DateTime.UtcNow.AddSeconds(5);   // a property: a static would go stale during a long suite run

    [Fact]
    public async Task A_row_claimed_by_one_worker_cannot_be_claimed_by_another_until_its_lease_ends()
    {
        using var t = new TestDb();
        await Enqueue(t);
        var a = Processor(t.Db, new ScriptedSender(_ => null));
        var b = Processor(t.Verify(), new ScriptedSender(_ => null));

        Assert.Single(await a.ClaimDueAsync(Now, 10));
        Assert.Empty(await b.ClaimDueAsync(Now, 10));                       // same lease window
        Assert.Single(await b.ClaimDueAsync(Now.AddSeconds(new EmailOutboxOptions().LeaseSeconds + 1), 10)); // never started: safe to take over
    }

    [Fact]
    public async Task Permanent_550_is_recorded_with_its_reason_and_never_retried()
    {
        using var t = new TestDb();
        var id = await Enqueue(t);
        var sender = new ScriptedSender(_ => Reply(SmtpStatusCode.MailboxUnavailable, "550 5.1.1 <someone@x.co> unknown"));

        await Processor(t.Db, sender).ProcessDueAsync(Now);
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);

        Assert.Equal(EmailOutboxMessage.FailurePermanent, row.FailureKind);
        Assert.Equal("smtp-550", row.LastError);                              // code only: no address, no text
        Assert.Null(row.SentAt);
        Assert.Equal(0, await Processor(t.Verify(), sender).ProcessDueAsync(Now.AddDays(1)));
        Assert.Equal(1, sender.Calls);
    }

    [Fact]
    public async Task Temporary_451_backs_off_and_is_retried_later()
    {
        using var t = new TestDb();
        var id = await Enqueue(t);
        var fail = true;
        var sender = new ScriptedSender(_ => fail ? Reply((SmtpStatusCode)451, "451 4.3.0 try later") : null);

        await Processor(t.Db, sender).ProcessDueAsync(Now);
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);
        Assert.Null(row.FailureKind);
        Assert.Equal("smtp-451", row.LastError);
        Assert.True(row.NextAttemptAt > Now);
        Assert.Null(row.ClaimedUntil);

        fail = false;
        Assert.Equal(1, await Processor(t.Verify(), sender).ProcessDueAsync(Now.AddHours(1)));
        Assert.NotNull((await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id)).SentAt);
    }

    [Fact]
    public async Task A_failure_after_the_message_went_out_is_ambiguous_and_not_resent()
    {
        using var t = new TestDb();
        var id = await Enqueue(t);
        var sender = new ScriptedSender(_ => new AmbiguousSendException(new IOException("connection reset")));

        await Processor(t.Db, sender).ProcessDueAsync(Now);
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);

        Assert.Equal(EmailOutboxMessage.FailureAmbiguous, row.FailureKind);
        Assert.Null(row.SentAt);
        Assert.Equal(0, await Processor(t.Verify(), sender).ProcessDueAsync(Now.AddDays(1)));
        Assert.Equal(1, sender.Calls);
    }

    [Fact]
    public async Task A_crash_after_send_started_is_ambiguous_on_recovery_and_not_resent()
    {
        using var t = new TestDb();
        var id = await Enqueue(t);
        await t.Db.EmailOutbox.Where(m => m.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.SendStartedAt, Now.AddMinutes(-10)).SetProperty(m => m.ClaimedUntil, Now.AddMinutes(-8))
            .SetProperty(m => m.Attempts, 1));
        var sender = new ScriptedSender(_ => null);

        Assert.Equal(0, await Processor(t.Verify(), sender).ProcessDueAsync(Now));
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);
        Assert.Equal(EmailOutboxMessage.FailureAmbiguous, row.FailureKind);
        Assert.Equal("lease-expired-after-send-start", row.LastError);
        Assert.Equal(0, sender.Calls);
    }

    [Fact]
    public async Task A_crash_after_claim_but_before_send_is_sent_by_the_next_worker()
    {
        using var t = new TestDb();
        var id = await Enqueue(t);
        await t.Db.EmailOutbox.Where(m => m.Id == id).ExecuteUpdateAsync(s => s.SetProperty(m => m.ClaimedUntil, Now.AddMinutes(-1)));
        var sender = new ScriptedSender(_ => null);

        Assert.Equal(1, await Processor(t.Verify(), sender).ProcessDueAsync(Now));
        Assert.NotNull((await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id)).SentAt);
    }

    [Fact]
    public async Task An_expired_reset_mail_is_never_sent()
    {
        using var t = new TestDb();
        var id = await Enqueue(t, d: new EmailDelivery(ExpiresAt: DateTime.UtcNow.AddSeconds(1)));
        var sender = new ScriptedSender(_ => null);

        await Processor(t.Db, sender).ProcessDueAsync(DateTime.UtcNow.AddMinutes(31));
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);

        Assert.Equal(EmailOutboxMessage.FailureExpired, row.FailureKind);
        Assert.Null(row.SentAt);
        Assert.Equal(0, sender.Calls);
    }

    [Fact]
    public async Task A_newer_mail_with_the_same_supersede_key_replaces_the_unsent_older_one()
    {
        using var t = new TestDb();
        var first = await Enqueue(t, d: new EmailDelivery(SupersedeKey: "pwreset:u1"));
        var second = await Enqueue(t, d: new EmailDelivery(SupersedeKey: "pwreset:u1"));
        var sender = new ScriptedSender(_ => null);

        await Processor(t.Verify(), sender).ProcessDueAsync(Now);
        var rows = await t.Verify().EmailOutbox.ToDictionaryAsync(m => m.Id);

        Assert.Equal(EmailOutboxMessage.FailureSuperseded, rows[first].FailureKind);
        Assert.Null(rows[first].SentAt);
        Assert.NotNull(rows[second].SentAt);
        Assert.Equal(1, sender.Calls);
    }

    [Fact]
    public async Task Unconfigured_smtp_never_marks_the_mail_sent()
    {
        using var t = new TestDb();
        var id = await Enqueue(t);
        var store = new SmtpSettingsStore(t.Db, new SmtpOptions(), new EphemeralDataProtectionProvider());
        var sender = new SmtpEmailSender(store, NullLogger<SmtpEmailSender>.Instance);

        await Processor(t.Db, sender).ProcessDueAsync(Now);
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);

        Assert.Null(row.SentAt);
        Assert.Equal("smtp-not-configured", row.LastError);
        Assert.Null(row.FailureKind);                                          // still retryable once an admin configures SMTP
    }

    [Fact]
    public async Task Rows_written_before_this_change_still_process()
    {
        using var t = new TestDb();
        var id = Guid.NewGuid();
        t.Db.EmailOutbox.Add(new EmailOutboxMessage { Id = id, ToJson = "[\"a@t.co\"]", Subject = "old", HtmlBody = "x", Attempts = 2,
            NextAttemptAt = Now.AddMinutes(-1), CreatedAt = Now.AddHours(-1), LastError = "old error" });
        await t.Db.SaveChangesAsync();

        Assert.Equal(1, await Processor(t.Verify(), new ScriptedSender(_ => null)).ProcessDueAsync(Now));
        Assert.NotNull((await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id)).SentAt);
    }

    [Theory]
    [InlineData(450, "temporary")] [InlineData(451, "temporary")] [InlineData(554, "permanent")] [InlineData(550, "permanent")]
    [InlineData(535, "temporary")] [InlineData(530, "temporary")]           // auth/config problems: an admin fixes them, mails must wait
    public void Smtp_replies_map_to_one_outcome(int code, string expected) =>
        Assert.Equal(expected, SmtpFailure.Classify(Reply((SmtpStatusCode)code, "x")).ToString().ToLowerInvariant());

    [Fact]
    public void Options_default_conservative_and_reject_nonsense()
    {
        var d = new EmailOutboxOptions();
        Assert.True(d.MaxPerMinute <= 120 && d.Concurrency == 1 && d.BatchSize <= 20);
        Assert.Throws<InvalidOperationException>(() => new EmailOutboxOptions { Concurrency = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new EmailOutboxOptions { Concurrency = 99 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new EmailOutboxOptions { MaxPerMinute = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new EmailOutboxOptions { MaxPerMinute = 100_000 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new EmailOutboxOptions { LeaseSeconds = 5 }.Validate());   // must outlive a send
        new EmailOutboxOptions { Concurrency = 4, MaxPerMinute = 900, BatchSize = 50 }.Validate();
    }

    [Fact]
    public async Task The_pacer_spaces_sends_to_the_configured_rate()
    {
        var pacer = new EmailSendPacer(1200);                                  // 50 ms apart
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 5; i++) await pacer.WaitTurnAsync(default);
        Assert.InRange(sw.ElapsedMilliseconds, 180, 10_000);   // the floor is the behaviour; the ceiling only guards a hang
    }
}
