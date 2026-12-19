using IPop.Application.Auth;
using IPop.Infrastructure.Auth;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPop.Tests;

/// Owner report 2026-12-18: users "suddenly signed out, then the right password no longer works until an admin
/// resets it". Prod had 245 users with FailedLoginCount > 0 (30 of them at 4) and 9 auth.locked in 7 days.
public class AuthLockoutTests
{
    private const string Nik = "20140312";
    private static readonly Argon2PasswordHasher Hasher = new();
    private static readonly JwtTokenService Tokens = new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Key"] = new string('k', 64) }).Build());

    private static AuthWorkflow Wf(TestDb t) => new(t.Verify(), Hasher, Tokens);
    private static LoginRequest Req(string pw, string device = "test-device") => new(Nik, pw, device);

    [Fact]
    public async Task Old_failures_do_not_add_up_to_a_lockout_weeks_later()
    {
        // The counter used to live forever: a typo per month locked a "Keep me signed in" user on the fifth one.
        using var t = new TestDb();
        t.AddUser(Nik);
        await t.Verify().Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.FailedLoginCount, 4));

        var r = await Wf(t).LoginAsync(Req("typo"), null, default);

        Assert.Equal(401, r.Item3);
        var u = await t.Verify().Users.SingleAsync();
        Assert.Equal(1, u.FailedLoginCount);
        Assert.Null(u.LockedUntil);
    }

    [Fact]
    public async Task Five_wrong_passwords_in_a_row_still_lock_the_account()
    {
        using var t = new TestDb();
        t.AddUser(Nik);
        for (var i = 0; i < 4; i++) Assert.Equal(401, (await Wf(t).LoginAsync(Req("bad"), null, default)).Item3);
        var fifth = await Wf(t).LoginAsync(Req("bad"), null, default);
        Assert.Equal(423, fifth.Item3);
        Assert.Contains("temporarily locked", fifth.Item2!.Message);
        Assert.Contains("15 minutes", fifth.Item2!.Message);

        var during = await Wf(t).LoginAsync(Req("1234"), null, default);
        Assert.Equal(423, during.Item3);
        Assert.Matches(@"temporarily locked.*Try again in \d+ minute", during.Item2!.Message);
    }

    [Fact]
    public async Task A_temporary_lock_does_not_sign_out_the_devices_already_signed_in()
    {
        // Five wrong guesses (a stale saved password, someone else typing) used to make every live session of the
        // owner 401 for 15 minutes: AccessTokenGuard rejected the account itself.
        using var t = new TestDb();
        var user = t.AddUser(Nik);
        Assert.Equal(200, (await Wf(t).LoginAsync(Req("1234"), null, default)).Item3);
        var family = (await t.Verify().AuthSessions.SingleAsync()).FamilyId;
        for (var i = 0; i < 5; i++) await Wf(t).LoginAsync(Req("bad"), null, default);
        Assert.NotNull((await t.Verify().Users.SingleAsync()).LockedUntil);

        Assert.Equal(AccessCheck.MustChangePassword, await AccessTokenGuard.CheckAsync(t.Verify(), user.Id, family, DateTime.UtcNow, default));
    }

    [Fact]
    public async Task An_admin_lock_still_rejects_live_tokens()
    {
        using var t = new TestDb();
        var user = t.AddUser(Nik);
        Assert.Equal(200, (await Wf(t).LoginAsync(Req("1234"), null, default)).Item3);
        var family = (await t.Verify().AuthSessions.SingleAsync()).FamilyId;
        await t.Verify().Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.LockedUntil, new DateTime(9999, 1, 1, 0, 0, 0, DateTimeKind.Utc)));

        Assert.Equal(AccessCheck.Rejected, await AccessTokenGuard.CheckAsync(t.Verify(), user.Id, family, DateTime.UtcNow, default));
    }

    [Fact]
    public async Task Deactivated_account_with_the_right_password_is_told_so_instead_of_wrong_password()
    {
        using var t = new TestDb();
        t.AddUser(Nik, active: false);

        var right = await Wf(t).LoginAsync(Req("1234"), null, default);
        Assert.Equal(403, right.Item3);
        Assert.Equal("deactivated", right.Item2!.Code);

        // A wrong password learns nothing about the account and does not count.
        var wrong = await Wf(t).LoginAsync(Req("nope"), null, default);
        Assert.Equal(401, wrong.Item3);
        Assert.Equal("invalid_credentials", wrong.Item2!.Code);
        Assert.Equal(0, (await t.Verify().Users.SingleAsync()).FailedLoginCount);
    }

    [Fact]
    public async Task Each_failed_sign_in_is_audited_with_the_client_that_sent_it()
    {
        // Prod only had auth.locked rows, so nobody could tell whether a person or a client with an old saved
        // password (Notifier, an app using "Sign in with iPop" password grant) caused the lock.
        using var t = new TestDb();
        t.AddUser(Nik);
        await Wf(t).LoginAsync(Req("bad", "oidc:idesk"), "10.0.0.9", default);

        var row = await t.Verify().AuditLogs.SingleAsync(a => a.Action == "auth.login_failed");
        Assert.Equal(Nik, row.ActorNik);
        Assert.Equal("10.0.0.9", row.IpAddress);
        Assert.Contains("oidc:idesk", row.DetailJson);
        Assert.DoesNotContain("bad", row.DetailJson);
    }

    [Fact]
    public async Task Wrong_passwords_typed_into_an_app_do_not_lock_the_iPop_account()
    {
        // Prod: 30 locks in 30 days from 192.168.2.136 = the iDesk server. iDesk tries the iPop password grant after
        // every failed iDesk sign-in (credential-validator.service.ts), so iDesk typos locked iPop accounts of
        // people who then could not sign in to iPop.
        using var t = new TestDb();
        t.AddUser(Nik);
        var attempts = new ClientLoginAttempts();
        AuthWorkflow W() => new(t.Verify(), Hasher, Tokens, null, attempts);

        for (var i = 0; i < 4; i++)
            Assert.Equal(401, (await W().PasswordGrantAsync(Req("idesk-typo"), "idesk", "192.168.2.136", default)).Item3);
        var fifth = await W().PasswordGrantAsync(Req("idesk-typo"), "idesk", "192.168.2.136", default);
        Assert.Equal(423, fifth.Item3);
        // Still refused to that app, even with the right password, until the window ends (no brute force via the app).
        Assert.Equal(423, (await W().PasswordGrantAsync(Req("1234"), "idesk", null, default)).Item3);

        var u = await t.Verify().Users.SingleAsync();
        Assert.Null(u.LockedUntil);
        Assert.Equal(0, u.FailedLoginCount);
        Assert.Equal(200, (await W().LoginAsync(Req("1234"), null, default)).Item3);
        Assert.Equal(5, await t.Verify().AuditLogs.CountAsync(a => a.Action == "auth.login_failed" && a.DetailJson!.Contains("oidc:idesk")));
    }

    [Fact]
    public async Task A_client_named_device_on_the_iPop_login_still_counts_against_the_account()
    {
        // The app channel is chosen by the server (/connect/token), never by the device string a browser sends.
        using var t = new TestDb();
        t.AddUser(Nik);
        for (var i = 0; i < 5; i++) await Wf(t).LoginAsync(Req("bad", "oidc:idesk"), null, default);
        Assert.NotNull((await t.Verify().Users.SingleAsync()).LockedUntil);
    }

    [Theory]
    [InlineData("20140312", "20******")]
    [InlineData("\nfail: forged", "?f********")]
    [InlineData("ab", "**")]
    public void The_block_log_masks_the_employee_ID(string nik, string masked)
        => Assert.Equal(masked, AuthWorkflow.MaskNik(nik));

    [Fact]
    public async Task A_multi_megabyte_username_from_an_app_counts_and_blocks_like_any_other()
    {
        using var t = new TestDb();
        var attempts = new ClientLoginAttempts();
        var huge = new string('7', 1024 * 1024);
        AuthWorkflow W() => new(t.Verify(), Hasher, Tokens, null, attempts);
        for (var i = 0; i < 4; i++)
            Assert.Equal(401, (await W().PasswordGrantAsync(new LoginRequest(huge, "x", null), "idesk", null, default)).Item3);
        Assert.Equal(4, attempts.Failures("idesk", huge));
        var fifth = await W().PasswordGrantAsync(new LoginRequest(huge, "x", null), "idesk", null, default);
        Assert.Equal("app_locked", fifth.Item2!.Code);
    }
}
