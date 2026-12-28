using System.Data.Common;
using System.Text.RegularExpressions;
using IPop.Application.Auth;
using IPop.Application.Email;
using IPop.Core.Entities;
using IPop.Infrastructure.Auth;
using IPop.Infrastructure.Email;
using IPop.Infrastructure.Persistence;
using MailKit.Net.Smtp;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

public class PasswordResetOutboxTests
{
    private const string Url = "https://fixture.invalid/reset";
    private static readonly Argon2PasswordHasher Hasher = new();
    private static PasswordResetService Service(IPopDbContext db, IEmailQueue? queue = null) =>
        new(db, Hasher, queue ?? new DbEmailQueue(db));

    [Fact]
    public async Task Failed_enqueue_does_not_invalidate_the_previously_issued_link()
    {
        using var fixture = new TestDb();
        var user = fixture.AddUser("fixture-reset-1");
        await CheckFailedEnqueue(() => fixture.Verify(), user, fault => new IPopDbContext(
            new DbContextOptionsBuilder<IPopDbContext>().UseSqlite(fixture.Db.Database.GetDbConnection()).AddInterceptors(fault).Options));
    }

    [Fact]
    public async Task A_superseded_reset_does_not_retry_after_its_inflight_attempt_fails_temporarily()
    {
        using var fixture = new TestDb();
        var user = fixture.AddUser("fixture-reset-2");
        await CheckTemporaryFailure(() => fixture.Verify(), user);
    }

    // Optional lab run; only an internal Docker test container may reach the uniquely named fixture database.
    [Theory]
    [InlineData("rollback")]
    [InlineData("temporary")]
    [InlineData("ordering")]
    public async Task Postgres_reset_issuance_and_retry_keep_the_valid_token_aligned_with_the_outbox(string scenario)
    {
        if (Environment.GetEnvironmentVariable("IPOP_RESET_OUTBOX_PG_LAB") is not { } password) return;
        IPopDbContext Context(DbCommandInterceptor? fault = null)
        {
            var builder = new DbContextOptionsBuilder<IPopDbContext>().UseNpgsql(
                new Npgsql.NpgsqlConnectionStringBuilder { Host = "s14v6-dec03-pg", Database = "reset_regression", Username = "lab", Password = password }.ConnectionString);
            if (fault is not null) builder.AddInterceptors(fault);
            return new IPopDbContext(builder.Options);
        }
        await using var setup = Context();
        if (scenario == "rollback")
        {
            await CheckFailedEnqueue(() => Context(), await AddUser(setup, "fail"), fault => Context(fault));
            return;
        }
        if (scenario == "temporary")
        {
            await CheckTemporaryFailure(() => Context(), await AddUser(setup, "temp"));
            return;
        }
        var user = await AddUser(setup, "order");
        await using var first = Context();
        await using var second = Context();
        var hold = new PausedQueue(new DbEmailQueue(first));
        var following = new PausedQueue(new DbEmailQueue(second));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var older = Service(first, hold).RequestAsync(new(user.Nik), Url, null, timeout.Token);
        await hold.Entered.Task.WaitAsync(timeout.Token);
        var newer = Service(second, following).RequestAsync(new(user.Email), Url, null, timeout.Token);
        try
        {
            // If issuance isn't serialized, deliberately let the second request enqueue first.
            var firstToProgress = await Task.WhenAny(following.Entered.Task, Task.Delay(300, timeout.Token));
            if (firstToProgress == following.Entered.Task)
            {
                following.Release.TrySetResult();
                await newer.WaitAsync(timeout.Token);
            }
        }
        finally
        {
            hold.Release.TrySetResult();
            following.Release.TrySetResult();
        }
        await Task.WhenAll(older, newer).WaitAsync(timeout.Token);
        await using var check = Context();
        var valid = Assert.Single(await check.PasswordResetTokens.Where(t => t.UserId == user.Id && t.ExpiresAt > DateTime.UtcNow).ToListAsync());
        var mail = Assert.Single(await check.EmailOutbox.Where(x => x.SupersedeKey == $"pwreset:{user.Id}" && x.FailureKind == null).ToListAsync());
        Assert.True(valid.TokenHash == PasswordResetService.Hash(Token(mail)), "The deliverable mail must carry the valid token");

        // Only the latest valid queued request should reach the fake SMTP sink.
        await check.EmailOutbox.Where(x => x.SupersedeKey != $"pwreset:{user.Id}" && x.SentAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.NextAttemptAt, DateTime.UtcNow.AddDays(1)));
        using var sink = new EmailOutboxHandoffTests.FakeSmtp(EmailOutboxHandoffTests.Mode.AcceptAfterData);
        var store = new SmtpSettingsStore(check, new SmtpOptions { Host = "127.0.0.1", Port = sink.Port,
            From = "sender@fixture.invalid", UseStartTls = false, ImplicitTls = false }, new EphemeralDataProtectionProvider());
        var sender = new SmtpEmailSender(store, NullLogger<SmtpEmailSender>.Instance);
        await new EmailOutboxProcessor(check, sender, NullLogger<EmailOutboxProcessor>.Instance).ProcessDueAsync(DateTime.UtcNow, timeout.Token);
        Assert.Equal(1, sink.DataReceived);
        Assert.Equal(mail.Id, await check.EmailOutbox.Where(x => x.SupersedeKey == $"pwreset:{user.Id}" && x.SentAt != null).Select(x => x.Id).SingleAsync());
    }

    private static async Task CheckFailedEnqueue(Func<IPopDbContext> context, User user, Func<RejectOutboxInsert, IPopDbContext> failingContext)
    {
        await using (var db = context()) await Service(db).RequestAsync(new(user.Nik), Url, null, default);
        var fault = new RejectOutboxInsert();
        await using (var db = failingContext(fault))
            await Assert.ThrowsAnyAsync<Exception>(() => Service(db).RequestAsync(new(user.Nik), Url, null, default));
        Assert.True(fault.Triggered, "The replacement must reach the synthetic enqueue fault");
        await using var verify = context();
        Assert.Equal(1, await verify.PasswordResetTokens.CountAsync(t => t.UserId == user.Id));
        var token = await verify.PasswordResetTokens.SingleAsync(t => t.UserId == user.Id);
        var mail = Assert.Single(await verify.EmailOutbox.Where(m => m.SupersedeKey == $"pwreset:{user.Id}").ToListAsync());
        Assert.True(token.ExpiresAt > DateTime.UtcNow);
        Assert.Null(mail.FailureKind);
        Assert.True(token.TokenHash == PasswordResetService.Hash(Token(mail)), "Rollback must preserve the original token and email together");
        Assert.Equal(1, await verify.AuditLogs.CountAsync(a => a.ActorNik == user.Nik && a.Action == "auth.password_reset_requested"));
    }

    private static async Task CheckTemporaryFailure(Func<IPopDbContext> context, User user)
    {
        await using (var db = context()) await Service(db).RequestAsync(new(user.Nik), Url, null, default);
        await using var worker = context();
        var older = await worker.EmailOutbox.Where(x => x.SupersedeKey == $"pwreset:{user.Id}").Select(x => x.Id).SingleAsync();
        var first = true;
        var sender = new ScriptedSender(async () =>
        {
            if (!first) return;
            first = false;
            await using var next = context();
            await Service(next).RequestAsync(new(user.Nik), Url, null, default);
            throw new SmtpCommandException(SmtpErrorCode.UnexpectedStatusCode, (SmtpStatusCode)451, "synthetic temporary rejection");
        });
        var processor = new EmailOutboxProcessor(worker, sender, NullLogger<EmailOutboxProcessor>.Instance);
        await processor.ProcessDueAsync(DateTime.UtcNow);
        await processor.ProcessDueAsync(DateTime.UtcNow.AddMinutes(3));
        var oldMail = await worker.EmailOutbox.AsNoTracking().SingleAsync(x => x.Id == older);
        Assert.Null(oldMail.SentAt);
        Assert.Contains(oldMail.FailureKind, new[] { EmailOutboxMessage.FailureSuperseded, EmailOutboxMessage.FailureExpired });
        Assert.Equal(1, await worker.EmailOutbox.CountAsync(x => x.SupersedeKey == $"pwreset:{user.Id}" && x.SentAt != null));
    }

    private static string Token(EmailOutboxMessage mail) => Regex.Match(mail.TextBody!, @"token=([A-Za-z0-9_-]+)").Groups[1].Value;

    private static async Task<User> AddUser(IPopDbContext db, string label)
    {
        var user = new User { Id = Guid.NewGuid(), Nik = $"lab-{label}-{Guid.NewGuid():N}"[..20], Name = "Fixture",
            Email = $"{Guid.NewGuid():N}@fixture.invalid", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    private sealed class RejectOutboxInsert : DbCommandInterceptor
    {
        public bool Triggered { get; private set; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData data,
            InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("INSERT INTO \"EmailOutbox\"", StringComparison.Ordinal))
            {
                Triggered = true;
                throw new InvalidOperationException("synthetic enqueue failure");
            }
            return base.ReaderExecutingAsync(command, data, result, ct);
        }
    }

    private sealed class PausedQueue(DbEmailQueue queue) : IEmailQueue
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task EnqueueAsync(EmailMessage msg, CancellationToken ct = default, EmailDelivery? delivery = null)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            await queue.EnqueueAsync(msg, ct, delivery);
        }
    }

    private sealed class ScriptedSender(Func<Task> send) : IEmailSender
    {
        public Task SendAsync(EmailMessage msg, CancellationToken ct = default) => send();
    }
}
