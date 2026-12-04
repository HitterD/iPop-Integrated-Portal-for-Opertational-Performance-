using System.Data.Common;
using IPop.Application.Email;
using IPop.Core.Entities;
using IPop.Infrastructure.Email;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

public class EmailOutboxClaimTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Claim_rechecks_backoff_and_attempt_budget_after_selecting_candidates(bool setBackoff)
    {
        using var fixture = new TestDb();
        await CheckAtomicClaim(fault => new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>()
            .UseSqlite(fixture.Db.Database.GetDbConnection()).AddInterceptors(fault).Options), fixture.Verify, setBackoff);
    }

    [Fact]
    public async Task Postgres_claim_rechecks_both_eligibility_predicates()
    {
        if (Environment.GetEnvironmentVariable("IPOP_RESET_OUTBOX_PG_LAB") is not { } password) return;
        IPopDbContext Context(DbCommandInterceptor? fault = null)
        {
            var builder = new DbContextOptionsBuilder<IPopDbContext>().UseNpgsql(
                new Npgsql.NpgsqlConnectionStringBuilder { Host = "s14v6-dec03-pg", Database = "claim_regression", Username = "lab", Password = password }.ConnectionString);
            if (fault is not null) builder.AddInterceptors(fault);
            return new IPopDbContext(builder.Options);
        }
        await CheckAtomicClaim(fault => Context(fault), () => Context(), true);
        await CheckAtomicClaim(fault => Context(fault), () => Context(), false);
    }

    private static async Task CheckAtomicClaim(Func<BeforeClaim, IPopDbContext> faultContext, Func<IPopDbContext> context, bool setBackoff)
    {
        await using var verify = context();
        var now = DateTime.UtcNow;
        var id = Guid.NewGuid();
        verify.EmailOutbox.Add(new EmailOutboxMessage { Id = id, ToJson = "[]", Subject = "fixture", HtmlBody = "x", CreatedAt = now, NextAttemptAt = now });
        await verify.SaveChangesAsync();
        var stale = new BeforeClaim(async () =>
        {
            if (setBackoff)
                await verify.EmailOutbox.Where(m => m.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.NextAttemptAt, now.AddMinutes(2)));
            else
                await verify.EmailOutbox.Where(m => m.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Attempts, EmailOutboxMessage.MaxAttempts));
        });
        await using var db = faultContext(stale);
        var processor = new EmailOutboxProcessor(db, new NoTransport(), NullLogger<EmailOutboxProcessor>.Instance);
        Assert.Empty(await processor.ClaimDueAsync(now, 10));
        Assert.True(stale.Triggered, "A state change must occur between selection and the conditional UPDATE");
        Assert.Null(await verify.EmailOutbox.Where(m => m.Id == id).Select(m => m.ClaimedUntil).SingleAsync());
        await verify.EmailOutbox.Where(m => m.Id == id).ExecuteDeleteAsync();
    }

    private sealed class BeforeClaim(Func<Task> mutate) : DbCommandInterceptor
    {
        public bool Triggered { get; private set; }
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (!Triggered && command.CommandText.Contains("SET \"ClaimedUntil\"", StringComparison.Ordinal))
            {
                Triggered = true;
                await mutate();
            }
            return result;
        }
    }

    private sealed class NoTransport : IEmailSender
    {
        public Task SendAsync(EmailMessage msg, CancellationToken ct = default) => throw new InvalidOperationException("Claims must not open SMTP");
    }
}
