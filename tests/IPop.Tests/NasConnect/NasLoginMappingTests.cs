using IPop.Application.Files;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IPop.Tests.NasConnect;

/// BIGIS #55 A/B: DSM sign-in codes are told apart, only a wrong password invalidates the stored row,
/// and every refusal is logged without the account name or password.
public class NasLoginMappingTests
{
    [Theory]
    [InlineData(400, NasFailure.BadCredentials)]
    [InlineData(401, NasFailure.AccountDisabled)]
    [InlineData(402, NasFailure.AccountDisabled)]
    [InlineData(403, NasFailure.OtpRequired)]
    [InlineData(404, NasFailure.OtpRequired)]
    [InlineData(406, NasFailure.OtpRequired)]
    [InlineData(407, NasFailure.IpBlocked)]
    [InlineData(408, NasFailure.PasswordExpired)]
    [InlineData(409, NasFailure.PasswordExpired)]
    [InlineData(410, NasFailure.PasswordExpired)]
    [InlineData(105, NasFailure.Other)]
    public void Auth_codes_map_to_causes(int code, NasFailure expected)
    {
        Assert.Equal(expected, NasFailures.FromAuthCode(code));
        Assert.Equal(expected, FakeNasGateway.Refused(code).Failure);
    }

    [Fact]
    public void Only_wrong_password_or_disabled_account_invalidates()
    {
        var invalidating = Enum.GetValues<NasFailure>().Where(f => f.InvalidatesCredential()).ToArray();
        Assert.Equal([NasFailure.BadCredentials, NasFailure.AccountDisabled], invalidating);
    }

    private static async Task<Guid> StoredUser(NasHarness h, string nik)
    {
        var user = h.Tdb.AddUser(nik);
        await h.Svc().SetCredentialAsync(user.Id, "spj", "alice", "pw", default);
        h.Cache.Remove(user.Id, "spj");
        return user.Id;
    }

    [Theory]
    [InlineData(407)]
    [InlineData(403)]
    [InlineData(408)]
    public async Task Stored_login_refused_for_other_reasons_keeps_credential_valid(int code)
    {
        using var h = new NasHarness();
        var userId = await StoredUser(h, "95001");
        h.Gw.OnAuth = (_, _, _, _) => throw FakeNasGateway.Refused(code);

        var ex = await Assert.ThrowsAsync<SynoException>(() => h.Svc().ListSharesAsync(userId, "spj", default));

        Assert.False(ex.IsAuthFailure);                       // 502, not "sign in again"
        Assert.Equal(NasFailures.FromAuthCode(code), ex.Failure);
        await using var v = h.Tdb.Verify();
        var row = await v.SynologyCredentials.AsNoTracking().SingleAsync(x => x.UserId == userId);
        Assert.False(row.IsInvalid);
        Assert.Null(row.InvalidatedAt);
    }

    [Fact]
    public async Task Stored_login_with_wrong_password_marks_invalid_with_timestamp()
    {
        using var h = new NasHarness();
        var userId = await StoredUser(h, "95002");
        h.Gw.OnAuth = (_, _, _, _) => throw FakeNasGateway.Refused(400);
        var before = DateTime.UtcNow.AddSeconds(-1);

        var ex = await Assert.ThrowsAsync<SynoException>(() => h.Svc().ListSharesAsync(userId, "spj", default));

        Assert.True(ex.IsAuthFailure);
        Assert.Equal("bad_credentials", ex.FailureCode);
        await using var v = h.Tdb.Verify();
        var row = await v.SynologyCredentials.AsNoTracking().SingleAsync(x => x.UserId == userId);
        Assert.True(row.IsInvalid);
        Assert.True(row.InvalidatedAt >= before);
    }

    [Fact]
    public async Task Re_entering_the_password_clears_InvalidatedAt()
    {
        using var h = new NasHarness();
        var userId = await StoredUser(h, "95003");
        h.Gw.OnAuth = (_, _, _, _) => throw FakeNasGateway.Refused(400);
        await Assert.ThrowsAsync<SynoException>(() => h.Svc().ListSharesAsync(userId, "spj", default));
        h.Gw.OnAuth = null;

        Assert.True((await h.Svc().SetCredentialAsync(userId, "spj", "alice", "new", default)).Ok);

        await using var v = h.Tdb.Verify();
        var row = await v.SynologyCredentials.AsNoTracking().SingleAsync(x => x.UserId == userId);
        Assert.False(row.IsInvalid);
        Assert.Null(row.InvalidatedAt);
    }

    [Fact]
    public async Task Every_refusal_is_logged_with_server_code_and_user_but_no_secrets()
    {
        using var h = new NasHarness();
        var user = h.Tdb.AddUser("95004");
        h.Gw.OnAuth = (_, _, _, _) => throw FakeNasGateway.Refused(407);

        await h.Svc().CheckCredentialAsync(user.Id, "spj", "secret.account", "Hunter2!", default);

        var warn = Assert.Single(h.Log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("spj", warn.Text);
        Assert.Contains("407", warn.Text);
        Assert.Contains(user.Id.ToString(), warn.Text);
        Assert.All(h.Log.Entries, e =>
        {
            Assert.DoesNotContain("secret.account", e.Text);
            Assert.DoesNotContain("Hunter2!", e.Text);
        });
    }

    [Theory]
    [InlineData(400, "bad_credentials")]
    [InlineData(406, "otp_required")]
    [InlineData(407, "ip_blocked")]
    [InlineData(410, "password_expired")]
    public async Task CheckCredential_returns_a_structured_code(int dsm, string code)
    {
        using var h = new NasHarness();
        var user = h.Tdb.AddUser("95005");
        h.Gw.OnAuth = (_, _, _, _) => throw FakeNasGateway.Refused(dsm);

        var r = await h.Svc().CheckCredentialAsync(user.Id, "spj", "alice", "pw", default);

        Assert.False(r.Ok);
        Assert.Equal(code, r.Code);
        Assert.Equal(NasFailures.Message(code), r.Error);
    }

    [Fact]
    public async Task CheckCredential_on_a_dead_link_does_not_leak_the_exception_name()
    {
        using var h = new NasHarness();
        var user = h.Tdb.AddUser("95006");
        h.Gw.OnAuth = (_, _, _, _) => throw new TaskCanceledException("The request was canceled due to HttpClient.Timeout");

        var r = await h.Svc().CheckCredentialAsync(user.Id, "krw", "alice", "pw", default);

        Assert.Equal("unreachable", r.Code);
        Assert.DoesNotContain("Exception", r.Error);
        Assert.DoesNotContain("HttpClient", r.Error);
    }

    [Fact]
    public async Task ConnectAll_reports_a_code_per_site()
    {
        using var h = new NasHarness();
        var user = h.Tdb.AddUser("95007");
        h.Gw.OnAuth = (server, _, _, _) => server switch
        {
            "spj" => throw FakeNasGateway.Refused(407),
            "krw" => throw new HttpRequestException("timeout"),
            "jtb" => throw FakeNasGateway.Refused(400),
            _ => Task.FromResult("sid"),
        };

        var r = (await h.Svc().ConnectAllAsync(user.Id, "alice", "pw", default)).ToDictionary(x => x.Server);

        Assert.Equal(("blocked", "ip_blocked"), (r["spj"].Status, r["spj"].Code));
        Assert.Equal(("unreachable", "unreachable"), (r["krw"].Status, r["krw"].Code));
        Assert.Equal(("rejected", "bad_credentials"), (r["jtb"].Status, r["jtb"].Code));
        Assert.Equal(("connected", "ok"), (r["smg"].Status, r["smg"].Code));
    }

    [Fact]
    public void InvalidatedAt_migration_only_adds_the_column_idempotently()
    {
        using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=not_used;Username=not_used;Password=not_used").Options);
        var migrations = db.GetService<IMigrationsAssembly>();
        var entry = Assert.Single(migrations.Migrations.Where(x => x.Key.EndsWith("_SynologyCredentialInvalidatedAt")));
        var ops = migrations.CreateMigration(entry.Value, db.Database.ProviderName!).UpOperations;

        var sql = Assert.IsType<SqlOperation>(Assert.Single(ops)).Sql;
        Assert.Contains("ADD COLUMN IF NOT EXISTS \"InvalidatedAt\"", sql);
        Assert.Contains("\"SynologyCredentials\"", sql);
        Assert.DoesNotContain("UPDATE", sql, StringComparison.OrdinalIgnoreCase);   // no data reset here
    }
}
