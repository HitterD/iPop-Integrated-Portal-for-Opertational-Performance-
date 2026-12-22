using System.Data.Common;
using System.Text.RegularExpressions;
using IPop.Application.Email;
using IPop.Core.Entities;
using IPop.Infrastructure.Email;
using IPop.Infrastructure.Persistence;
using MailKit.Net.Smtp;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// PR #14 review findings: a database error after the server accepted a mail must never lead to a resend, one bad login
/// must not be repeated row after row, bad recipient data is final, an unconfigured SMTP must not use up attempts, a link
/// that expires while waiting for the pacer is not sent, and the supersede step is atomic.
public class EmailOutboxPrReviewTests
{
    /// Synthetic persistence failure: throws for commands whose SQL matches while armed.
    private sealed class FailOn(Regex match, bool afterWrite = false) : DbCommandInterceptor
    {
        public bool Armed = true;
        private void Check(DbCommand c) { if (Armed && match.IsMatch(c.CommandText)) throw new InvalidOperationException("db down"); }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<int> r, CancellationToken ct = default)
        { if (!afterWrite) Check(c); return base.NonQueryExecutingAsync(c, e, r, ct); }
        public override ValueTask<int> NonQueryExecutedAsync(DbCommand c, CommandExecutedEventData e, int r, CancellationToken ct = default)
        { if (afterWrite) Check(c); return base.NonQueryExecutedAsync(c, e, r, ct); }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r, CancellationToken ct = default)
        { if (!afterWrite) Check(c); return base.ReaderExecutingAsync(c, e, r, ct); }
    }

    private sealed class CountingSender(Func<int, Exception?>? script = null) : IEmailSender
    {
        public int Calls;
        public Task SendAsync(EmailMessage msg, CancellationToken ct = default)
        {
            var n = Interlocked.Increment(ref Calls);
            if (script?.Invoke(n) is { } ex) throw ex;
            return Task.CompletedTask;
        }
    }

    private static IPopDbContext Faulty(TestDb t, FailOn fault) =>
        new(new DbContextOptionsBuilder<IPopDbContext>().UseSqlite(t.Db.Database.GetDbConnection()).AddInterceptors(fault).Options);

    private static EmailOutboxProcessor Processor(IPopDbContext db, IEmailSender s, EmailOutboxOptions? o = null, EmailSendPacer? pacer = null) =>
        new(db, s, NullLogger<EmailOutboxProcessor>.Instance, null, o ?? new EmailOutboxOptions(), pacer);

    private static DateTime Now => DateTime.UtcNow.AddSeconds(5);

    private static async Task<Guid> Enqueue(TestDb t, string to = "a@t.co", EmailDelivery? d = null)
    {
        await new DbEmailQueue(t.Db).EnqueueAsync(new EmailMessage([to], "Hi", "<p>x</p>"), default, d);
        return (await t.Verify().EmailOutbox.OrderByDescending(m => m.CreatedAt).FirstAsync()).Id;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_database_error_after_the_server_accepted_the_mail_never_makes_it_retryable(bool afterWrite)
    {
        using var t = new TestDb();
        using var sink = new EmailOutboxHandoffTests.FakeSmtp(EmailOutboxHandoffTests.Mode.AcceptAfterData);
        var id = await Enqueue(t);
        var fault = new FailOn(new Regex("SET\\s+\"SentAt\""), afterWrite);
        await using var db = Faulty(t, fault);
        var store = new SmtpSettingsStore(db, new SmtpOptions { Host = "127.0.0.1", Port = sink.Port, From = "sender@example.invalid", UseStartTls = false, ImplicitTls = false }, new EphemeralDataProtectionProvider());
        var sender = new SmtpEmailSender(store, NullLogger<SmtpEmailSender>.Instance);

        await Processor(db, sender).ProcessDueAsync(Now);
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);

        Assert.Equal(1, sink.DataReceived);
        Assert.Equal(afterWrite, row.SentAt.HasValue);
        Assert.NotNull(row.SendStartedAt);
        Assert.Equal(!afterWrite, row.ClaimedUntil.HasValue);
        Assert.Null(row.FailureKind);
        Assert.Null(row.LastError);
        fault.Armed = false;
        Assert.Equal(0, await Processor(t.Verify(), sender).ProcessDueAsync(DateTime.UtcNow.AddMinutes(10)));
        Assert.Equal(afterWrite ? null : EmailOutboxMessage.FailureAmbiguous,
            (await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id)).FailureKind);
        Assert.Equal(1, sink.DataReceived);
    }

    [Fact]
    public async Task A_database_error_while_recording_a_clear_failure_leaves_the_row_in_flight_not_retryable()
    {
        using var t = new TestDb();
        var id = await Enqueue(t);
        var fault = new FailOn(new Regex("SET\\s+\"LastError\""));             // the failure write fails
        await using var db = Faulty(t, fault);
        var sender = new CountingSender(_ => new SmtpCommandException(SmtpErrorCode.UnexpectedStatusCode, (SmtpStatusCode)451, "x"));

        await Processor(db, sender).ProcessDueAsync(Now);
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);

        Assert.NotNull(row.SendStartedAt);
        fault.Armed = false;
        Assert.Equal(0, await Processor(t.Verify(), sender).ProcessDueAsync(DateTime.UtcNow.AddMinutes(10)));
        Assert.Equal(1, sender.Calls);
    }

    [Theory]
    [InlineData("auth")] [InlineData("535")] [InlineData("unconfigured")] [InlineData("unreachable")]
    public async Task A_login_or_server_problem_stops_the_batch_instead_of_trying_every_row(string kind)
    {
        using var t = new TestDb();
        for (var i = 0; i < 3; i++) await Enqueue(t, $"u{i}@t.co");
        Exception ex = kind switch
        {
            "auth" => new MailKit.Security.AuthenticationException("bad"),
            "535" => new SmtpCommandException(SmtpErrorCode.UnexpectedStatusCode, (SmtpStatusCode)535, "x"),
            "unconfigured" => new NotConfiguredException(),
            _ => new NotHandedOverException(new System.Net.Sockets.SocketException()),
        };
        var sender = new CountingSender(_ => ex);

        var handled = await Processor(t.Db, sender).ProcessDueAsync(Now);
        var rows = await t.Verify().EmailOutbox.OrderBy(m => m.CreatedAt).ToListAsync();

        Assert.Equal(1, sender.Calls);
        Assert.Equal(0, handled); // tells the worker to wait before opening another batch
        Assert.Equal(kind == "unconfigured" ? [0, 0, 0] : [1, 0, 0], rows.Select(r => r.Attempts));   // an unconfigured server uses up nothing
        Assert.All(rows, r => Assert.Null(r.ClaimedUntil));                    // the rest are free again, untouched
        Assert.All(rows, r => Assert.Null(r.FailureKind));
    }

    [Theory]
    [InlineData("not an address")] [InlineData("")] [InlineData(null)]
    public async Task An_unreadable_recipient_is_final_and_never_tries_the_server(string? to)
    {
        using var t = new TestDb();
        var id = await Enqueue(t, to!); // simulates malformed data already stored in the queue
        var sink = new CountingSender();

        await Processor(t.Db, sink).ProcessDueAsync(Now);
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);

        Assert.Equal(0, sink.Calls);
        Assert.Equal(EmailOutboxMessage.FailurePermanent, row.FailureKind);
        Assert.Equal("bad-recipient", row.LastError);
        Assert.Equal(EmailOutboxMessage.MaxAttempts, row.Attempts);
    }

    [Fact]
    public async Task A_corrupt_recipient_list_is_final_not_retried_eight_times()
    {
        using var t = new TestDb();
        var id = await Enqueue(t);
        await t.Db.EmailOutbox.Where(m => m.Id == id).ExecuteUpdateAsync(s => s.SetProperty(m => m.ToJson, "{not json"));

        await Processor(t.Verify(), new CountingSender()).ProcessDueAsync(Now);
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);

        Assert.Equal(EmailOutboxMessage.FailurePermanent, row.FailureKind);
        Assert.Equal("bad-recipient", row.LastError);
    }

    [Fact]
    public async Task An_unconfigured_smtp_keeps_the_mail_queued_and_never_uses_up_its_attempts()
    {
        using var t = new TestDb();
        var id = await Enqueue(t);
        var sender = new CountingSender(_ => new NotConfiguredException());
        var p = Processor(t.Db, sender);

        for (var h = 1; h <= EmailOutboxMessage.MaxAttempts + 2; h++) await p.ProcessDueAsync(DateTime.UtcNow.AddHours(h));
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);

        Assert.Equal(0, row.Attempts);
        Assert.Null(row.FailureKind);
        Assert.Equal("smtp-not-configured", row.LastError);
        // an admin configures SMTP: the same mail goes out
        var ok = new CountingSender();
        Assert.Equal(1, await Processor(t.Verify(), ok).ProcessDueAsync(DateTime.UtcNow.AddHours(48)));
        Assert.NotNull((await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id)).SentAt);
    }

    [Fact]
    public async Task A_reset_link_that_expires_between_the_claim_clock_and_send_clock_is_not_sent()
    {
        using var t = new TestDb();
        var id = await Enqueue(t, d: new EmailDelivery(ExpiresAt: DateTime.UtcNow.AddMinutes(-1)));
        var claimClock = DateTime.UtcNow.AddMinutes(-2);                       // claimed when the link was still valid
        await t.Db.EmailOutbox.Where(m => m.Id == id).ExecuteUpdateAsync(s => s.SetProperty(m => m.NextAttemptAt, claimClock.AddMinutes(-1)));
        var sender = new CountingSender();

        await Processor(t.Verify(), sender).ProcessDueAsync(claimClock);
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);

        Assert.Equal(0, sender.Calls);
        Assert.Equal(EmailOutboxMessage.FailureExpired, row.FailureKind);
        Assert.Null(row.SendStartedAt);
    }

    [Fact]
    public async Task A_reset_link_that_expires_while_connecting_never_reaches_smtp_data()
    {
        using var t = new TestDb();
        using var sink = new EmailOutboxHandoffTests.FakeSmtp(EmailOutboxHandoffTests.Mode.GatedGreeting);
        var expiresAt = DateTime.UtcNow.AddSeconds(4);
        var id = await Enqueue(t, d: new EmailDelivery(ExpiresAt: expiresAt));
        var store = new SmtpSettingsStore(t.Db, new SmtpOptions { Host = "127.0.0.1", Port = sink.Port, From = "sender@example.invalid", UseStartTls = false, ImplicitTls = false }, new EphemeralDataProtectionProvider());
        var sender = new SmtpEmailSender(store, NullLogger<SmtpEmailSender>.Instance);
        var processor = Processor(t.Db, sender);

        var run = processor.ProcessDueAsync(DateTime.UtcNow);
        await sink.Connected.WaitAsync(TimeSpan.FromSeconds(3));
        var wait = expiresAt.AddMilliseconds(100) - DateTime.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait);
        sink.ReleaseGreeting();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        await processor.ProcessDueAsync(DateTime.UtcNow);
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);

        Assert.Equal(0, sink.DataReceived);
        Assert.Null(row.SentAt);
        Assert.Equal(EmailOutboxMessage.FailureExpired, row.FailureKind);
    }

    [Fact]
    public async Task SentAt_is_when_the_server_accepted_the_mail_not_when_the_batch_started()
    {
        using var t = new TestDb();
        var id = await Enqueue(t);
        var batchClock = DateTime.UtcNow.AddHours(2);                          // a processor clock far from the real send time

        await Processor(t.Db, new CountingSender()).ProcessDueAsync(batchClock);
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);

        Assert.InRange(row.SentAt!.Value, DateTime.UtcNow.AddSeconds(-30), DateTime.UtcNow.AddSeconds(1));
    }

    [Fact]
    public async Task A_failed_supersede_enqueue_does_not_leave_the_older_link_superseded()
    {
        using var t = new TestDb();
        var older = await Enqueue(t, d: new EmailDelivery(DateTime.UtcNow.AddMinutes(30), "pwreset:u1"));
        var fault = new FailOn(new Regex("INSERT INTO \"EmailOutbox\""));
        await using var db = Faulty(t, fault);

        await Assert.ThrowsAnyAsync<Exception>(() => new DbEmailQueue(db)
            .EnqueueAsync(new EmailMessage(["a@t.co"], "Hi", "<p>x</p>"), default, new EmailDelivery(DateTime.UtcNow.AddMinutes(30), "pwreset:u1")));

        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == older);
        Assert.Null(row.FailureKind);                                          // still the one valid link
        Assert.Equal(1, await t.Verify().EmailOutbox.CountAsync());
    }

    [Fact]
    public void Admin_test_mail_still_shows_the_friendly_message_for_wrapped_connection_problems()
    {
        Assert.Equal("Could not reach the mail server. Check the server name and port.",
            IPop.Api.Endpoints.EmailSettingsEndpoints.Friendly(new NotHandedOverException(new System.Net.Sockets.SocketException())));
        Assert.Equal("The mail server did not answer in time.",
            IPop.Api.Endpoints.EmailSettingsEndpoints.Friendly(new NotHandedOverException(new OperationCanceledException())));
        Assert.Contains("may have been delivered",
            IPop.Api.Endpoints.EmailSettingsEndpoints.Friendly(new AmbiguousSendException(new IOException())));
    }

    [Fact]
    public void Default_rate_is_the_rate_production_already_had()
    {
        var d = new EmailOutboxOptions();
        Assert.Equal(80, d.MaxPerMinute);                                      // 20 mails per 15 s before this change
        Assert.Equal(1, d.Concurrency);
        Assert.Equal(20, d.BatchSize);
    }
}
