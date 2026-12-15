using IPop.Application.Files;
using IPop.Infrastructure.Files;
using IPop.Web.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests.NasConnect;

/// Fixes from the independent review of PR #19 (BIGIS #55).
public class NasReviewFixTests
{
    private static async Task<Guid> StoredUser(NasHarness h, string nik, string server = "spj")
    {
        var user = h.Tdb.AddUser(nik);
        var saved = h.Gw.OnAuth;
        h.Gw.OnAuth = null;
        await h.Svc().SetCredentialAsync(user.Id, server, "u" + nik, "pw", default);
        h.Gw.OnAuth = saved;
        h.Cache.Remove(user.Id, server);
        h.Cache.ForgetOutcome(user.Id, server);
        h.Gw.Logins.Clear();
        return user.Id;
    }

    private static async Task<string> State(NasHarness h, Guid userId, string server) =>
        (await h.Svc().GetSiteStatusesAsync(userId, default)).Single(s => s.Server == server).State;

    // ── 1. no retry storm, no self-inflicted brake ──

    [Fact]
    public async Task An_expired_stored_password_is_not_retried_on_every_request()
    {
        var clock = new ManualClock();
        using var h = new NasHarness(new SynologySessionCache(clock));
        var userId = await StoredUser(h, "99001");
        h.Gw.OnAuth = (_, _, _, _) => throw FakeNasGateway.Refused(408);

        for (var i = 0; i < 6; i++)
        {
            var ex = await Assert.ThrowsAsync<SynoException>(() => h.Svc().ListSharesAsync(userId, "spj", default));
            Assert.Equal(NasFailure.PasswordExpired, ex.Failure);
        }
        Assert.Equal(1, h.Gw.AuthCalls);
        Assert.False(h.Cache.Brake.IsHeld("spj", out _, out _));

        // Signing in again (new password) clears it at once.
        h.Gw.OnAuth = null;
        Assert.True((await h.Svc().SetCredentialAsync(userId, "spj", "u99001", "new", default)).Ok);
        h.Cache.Remove(userId, "spj");
        Assert.NotEmpty(await h.Svc().ListSharesAsync(userId, "spj", default));
    }

    [Fact]
    public async Task One_user_alone_can_never_trip_the_nas_wide_brake()
    {
        var clock = new ManualClock();
        using var h = new NasHarness(new SynologySessionCache(clock));
        var userId = await StoredUser(h, "99002");
        h.Gw.OnAuth = (_, _, _, _) => throw FakeNasGateway.Refused(105);   // Other: cached only 2 min

        for (var round = 0; round < 5; round++)
        {
            await Assert.ThrowsAsync<SynoException>(() => h.Svc().ListSharesAsync(userId, "spj", default));
            clock.Advance(SynologySessionCache.StoredOtherFailureFor + TimeSpan.FromSeconds(1));
        }
        for (var i = 0; i < 5; i++)                                          // typos in the dialog
            await h.Svc().CheckCredentialAsync(userId, "spj", "u", "typo", default);
        h.Gw.OnAuth = (_, _, _, _) => throw FakeNasGateway.Refused(400);
        for (var i = 0; i < 5; i++)
            await h.Svc().CheckCredentialAsync(userId, "spj", "u", "typo", default);

        Assert.False(h.Cache.Brake.IsHeld("spj", out _, out _));
    }

    [Fact]
    public void Typed_wrong_passwords_trip_the_brake_only_at_a_high_threshold_but_407_at_once()
    {
        var brake = new NasLoginBrake(new ManualClock());
        for (var i = 0; i < NasLoginBrake.InteractiveBadPasswordThreshold - 1; i++)
            brake.RecordFailure("smg", NasFailure.BadCredentials, "user" + i, interactive: true);
        Assert.False(brake.IsHeld("smg", out _, out _));
        brake.RecordFailure("smg", NasFailure.BadCredentials, "last", interactive: true);
        Assert.True(brake.IsHeld("smg", out var held, out _));
        Assert.Equal(NasFailure.Held, held);

        brake.RecordFailure("krw", NasFailure.IpBlocked, "one", interactive: true);
        Assert.True(brake.IsHeld("krw", out var blocked, out _));
        Assert.Equal(NasFailure.IpBlocked, blocked);
    }

    // ── 2. the login can't outlast the browser ──

    [Fact]
    public void Sign_in_and_calls_end_before_the_browser_gives_up()
    {
        Assert.InRange(HttpSynologyGateway.LoginTimeout, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(20));
        Assert.True(HttpSynologyGateway.ShortTimeout < ResilientHandler.NasReadTimeout);
        Assert.True(HttpSynologyGateway.LoginTimeout < ResilientHandler.NasReadTimeout);
    }

    [Fact]
    public void A_failed_or_unanswered_check_shows_not_answering_never_checking()
    {
        var row = new CredentialStatusDto(true, false, "d", "krw");
        Assert.Equal("timeout", NasSiteView.KeyFor(NasSiteView.AfterCheck("krw", null), row, false));
        Assert.Equal("timeout", NasSiteView.KeyFor(NasSiteView.AfterCheck("krw", new("krw", SiteStates.Unchecked, "d", null, null)), row, false));
        var ok = new SiteStatusDto("krw", SiteStates.Connected, "d", null, null);
        Assert.Same(ok, NasSiteView.AfterCheck("krw", ok));
    }

    // ── 3. user failures on "ict" don't stop the service account ──

    [Fact]
    public async Task User_failures_on_ict_do_not_hold_the_service_account()
    {
        var clock = new ManualClock();
        using var h = new NasHarness(new SynologySessionCache(clock), new()
        {
            ["Synology:ServiceAccount:Username"] = "svc",
            ["Synology:ServiceAccount:Password"] = "right",
            ["Synology:ServiceAccount:Server"] = "ict",
        });
        var users = new List<Guid>();
        for (var i = 0; i < NasLoginBrake.DistinctActorThreshold; i++) users.Add(await StoredUser(h, "9903" + i, "ict"));
        h.Gw.OnAuth = (_, u, _, _) => u == "svc" ? Task.FromResult("svc-sid") : throw FakeNasGateway.Refused(400);
        foreach (var u in users)
            await Assert.ThrowsAsync<SynoException>(() => h.Svc().ListSharesAsync(u, "ict", default));
        Assert.True(h.Cache.Brake.IsHeld("ict", out _, out _));

        await using var s = await h.Svc().DownloadAsServiceAsync("/chat/a.png", default);
        Assert.Contains(h.Gw.Logins, l => l.User == "svc");
    }

    // ── 4. a typo doesn't turn a working site into "Wrong password" ──

    [Fact]
    public async Task A_typo_in_the_dialog_keeps_a_working_site_connected()
    {
        using var h = new NasHarness();
        var userId = await StoredUser(h, "99004");
        await h.Svc().ListSharesAsync(userId, "spj", default);
        Assert.Equal(SiteStates.Connected, await State(h, userId, "spj"));

        h.Gw.OnAuth = (_, _, _, _) => throw FakeNasGateway.Refused(400);
        Assert.Equal("bad_credentials", (await h.Svc().CheckCredentialAsync(userId, "spj", "u", "typo", default)).Code);

        Assert.Equal(SiteStates.Connected, await State(h, userId, "spj"));
        await using var v = h.Tdb.Verify();
        Assert.False(v.SynologyCredentials.Single(x => x.UserId == userId).IsInvalid);
    }

    // ── 5. "blocked" ends with the hold, and a check with a live session clears it ──

    [Fact]
    public async Task Blocked_expires_with_the_hold()
    {
        var clock = new ManualClock();
        using var h = new NasHarness(new SynologySessionCache(clock));
        var userId = await StoredUser(h, "99005");
        h.Gw.OnAuth = (_, _, _, _) => throw FakeNasGateway.Refused(407);
        await h.Svc().CheckSiteAsync(userId, "spj", default);
        Assert.Equal(SiteStates.Blocked, await State(h, userId, "spj"));

        clock.Advance(NasLoginBrake.BlockedHoldFor + TimeSpan.FromSeconds(1));
        Assert.Equal(SiteStates.Unchecked, await State(h, userId, "spj"));
    }

    [Fact]
    public async Task Check_with_a_live_session_replaces_a_stale_outcome()
    {
        using var h = new NasHarness();
        var userId = await StoredUser(h, "99006");
        await h.Svc().ListSharesAsync(userId, "spj", default);               // live sid
        h.Cache.RecordOutcome(userId, "spj", NasFailure.Unreachable);         // stale
        h.Gw.Logins.Clear();

        var s = await h.Svc().CheckSiteAsync(userId, "spj", default);

        Assert.Equal(SiteStates.Connected, s.State);
        Assert.Equal(0, h.Gw.AuthCalls);                                     // no new sign-in needed
    }

    // ── 6. a refusal without a DSM code is "other", never a wrong password ──

    [Fact]
    public async Task A_refusal_without_a_code_does_not_invalidate_the_stored_row()
    {
        Assert.Equal(NasFailure.Other, NasFailures.FromAuthCode(null));
        using var h = new NasHarness();
        var userId = await StoredUser(h, "99007");
        h.Gw.OnAuth = (_, _, _, _) => throw new SynoException("Synology auth failed (code )", null, authFailure: true);

        var ex = await Assert.ThrowsAsync<SynoException>(() => h.Svc().ListSharesAsync(userId, "spj", default));

        Assert.Equal(NasFailure.Other, ex.Failure);
        Assert.False(ex.IsAuthFailure);
        await using var v = h.Tdb.Verify();
        Assert.False((await v.SynologyCredentials.AsNoTracking().SingleAsync(x => x.UserId == userId)).IsInvalid);
    }
}
