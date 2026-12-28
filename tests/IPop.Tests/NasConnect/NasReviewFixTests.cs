using IPop.Application.Files;
using IPop.Infrastructure.Files;
using IPop.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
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
    public void Stored_and_typed_refusals_share_one_ceiling_below_dsm_auto_block_and_407_holds_at_once()
    {
        var brake = new NasLoginBrake(new ManualClock());
        Assert.Equal(6, brake.Options.MaxFailures);
        Assert.True(brake.Options.MaxFailures < 10);              // DSM default Auto Block: 10 in 5 min
        // 3 stored refusals (user a) + 2 typed (user b) = 5: still open.
        for (var i = 0; i < 3; i++) brake.RecordFailure("smg", NasFailure.PasswordExpired, "a");
        for (var i = 0; i < 2; i++) brake.RecordFailure("smg", NasFailure.BadCredentials, "b");
        Assert.False(brake.IsHeld("smg", out _, out _));
        brake.RecordFailure("smg", NasFailure.BadCredentials, "b");   // 6th, two users: hold
        Assert.True(brake.IsHeld("smg", out var held, out _));
        Assert.Equal(NasFailure.Held, held);

        brake.RecordFailure("krw", NasFailure.IpBlocked, "one");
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
    public void A_failed_check_never_stays_on_checking()
    {
        var row = new CredentialStatusDto(true, false, "d", "krw");
        // iPop failing to ask is its own error, never "Not answering" (audit C-2); an API that still says unchecked stays "Not answering".
        Assert.Equal("ipop", NasSiteView.KeyFor(NasSiteView.AfterCheck("krw", null), row, false));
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
        for (var i = 0; i < h.Cache.Brake.Options.MaxFailures; i++) users.Add(await StoredUser(h, "9903" + i, "ict"));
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

    // ── re-review: one configurable ceiling ──

    [Fact]
    public void One_user_alone_never_trips_even_far_past_the_ceiling()
    {
        var brake = new NasLoginBrake(new ManualClock());
        for (var i = 0; i < 30; i++) brake.RecordFailure("spj", i % 2 == 0 ? NasFailure.BadCredentials : NasFailure.PasswordExpired, "only-user");
        Assert.False(brake.IsHeld("spj", out _, out _));
    }

    [Fact]
    public void Ceiling_comes_from_config_with_a_per_site_override_and_a_floor()
    {
        var cfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Files:NasBrake:MaxFailures"] = "8",
            ["Files:NasBrake:Sites:krw"] = "3",
            ["Files:NasBrake:Sites:jtb"] = "0",
        }).Build();
        var opt = NasBrakeOptions.From(cfg);
        Assert.Equal(8, opt.MaxFor("spj"));
        Assert.Equal(3, opt.MaxFor("krw"));
        Assert.Equal(NasBrakeOptions.Floor, opt.MaxFor("jtb"));
        Assert.Equal(6, NasBrakeOptions.From(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()).MaxFor("spj"));

        var brake = new NasLoginBrake(new ManualClock(), opt);
        brake.RecordFailure("krw", NasFailure.BadCredentials, "a");
        brake.RecordFailure("krw", NasFailure.BadCredentials, "b");
        Assert.False(brake.IsHeld("krw", out _, out _));
        brake.RecordFailure("krw", NasFailure.BadCredentials, "a");
        Assert.True(brake.IsHeld("krw", out _, out _));                 // KRW's own ceiling of 3
        brake.RecordFailure("service:krw", NasFailure.BadCredentials, "service");
        Assert.False(brake.IsHeld("service:krw", out _, out _));        // the service key is separate
    }

    [Fact]
    public void Api_reads_the_ceiling_from_the_files_section()
    {
        var root = NotifierLinkTests.RepoRoot();
        var program = File.ReadAllText(Path.Combine(root, "src", "IPop.Api", "Program.cs"));
        var settings = File.ReadAllText(Path.Combine(root, "src", "IPop.Api", "appsettings.json"));
        Assert.Contains("NasBrakeOptions.From(", program);
        Assert.Contains("\"NasBrake\"", settings);
        Assert.Contains("\"MaxFailures\": 6", settings);
    }

    private sealed class GarbledNas(FakeNasGateway inner) : IPop.Application.Files.ISynologyGateway
    {
        public Task<string> AuthAsync(string s, string u, string p, CancellationToken ct) => inner.AuthAsync(s, u, p, ct);
        public Task<IReadOnlyList<string>> ListSharesAsync(string s, string sid, CancellationToken ct) => inner.ListSharesAsync(s, sid, ct);
        public Task<IReadOnlyList<SynoItem>> ListFolderAsync(string s, string sid, string p, CancellationToken ct) => inner.ListFolderAsync(s, sid, p, ct);
        public Task<Stream> DownloadAsync(string s, string sid, string p, CancellationToken ct) => inner.DownloadAsync(s, sid, p, ct);
        public Task UploadAsync(string s, string sid, string d, string f, Stream c, CancellationToken ct) => inner.UploadAsync(s, sid, d, f, c, ct);
        public Task DeleteAsync(string s, string sid, string p, CancellationToken ct) => inner.DeleteAsync(s, sid, p, ct);
        public Task RenameAsync(string s, string sid, string p, string n, CancellationToken ct) => inner.RenameAsync(s, sid, p, n, ct);
        public Task CreateFolderAsync(string s, string sid, string f, string n, CancellationToken ct) => inner.CreateFolderAsync(s, sid, f, n, ct);
        public Task CopyMoveAsync(string s, string sid, IEnumerable<string> p, string d, bool r, bool o, CancellationToken ct) => inner.CopyMoveAsync(s, sid, p, d, r, o, ct);
        public Task<SynoShareLink> CreateSharingLinkAsync(string s, string sid, string p, string? pw, int? e, CancellationToken ct) => inner.CreateSharingLinkAsync(s, sid, p, pw, e, ct);
        public Task<IReadOnlyList<SynoShareLink>> ListSharingLinksAsync(string s, string sid, CancellationToken ct) => inner.ListSharingLinksAsync(s, sid, ct);
        public Task DeleteSharingLinkAsync(string s, string sid, string id, CancellationToken ct) => inner.DeleteSharingLinkAsync(s, sid, id, ct);
        public Task<SynoStorageInfo> GetStorageInfoAsync(string s, string sid, CancellationToken ct) => throw new System.Text.Json.JsonException("garbled");
    }

    [Fact]
    public async Task A_garbled_answer_in_the_status_probe_is_not_answering_not_a_500()
    {
        using var h = new NasHarness();
        var userId = await StoredUser(h, "99008");
        await h.Svc().ListSharesAsync(userId, "spj", default);               // live sid, so the probe calls storage
        var svc = new FileAccessService(new IPop.Infrastructure.Persistence.IPopDbContext(h.Tdb.Options), new GarbledNas(h.Gw),
            h.Protector, h.Cfg, h.Log, h.Cache);

        var s = await svc.CheckSiteAsync(userId, "spj", default);

        Assert.Equal(SiteStates.Slow, s.State);
    }

    // ── delta review: per-user hold, sliding window, database errors ──

    [Fact]
    public async Task One_user_reaching_the_ceiling_is_paused_alone()
    {
        using var h = new NasHarness();
        var me = h.Tdb.AddUser("99101");
        var other = h.Tdb.AddUser("99102");
        h.Gw.OnAuth = (_, _, _, _) => throw FakeNasGateway.Refused(400);
        var max = h.Cache.Brake.Options.MaxFailures;

        for (var i = 0; i < max; i++)
            Assert.Equal("bad_credentials", (await h.Svc().CheckCredentialAsync(me.Id, "spj", "u", "typo" + i, default)).Code);
        h.Gw.Logins.Clear();

        Assert.Equal("held", (await h.Svc().CheckCredentialAsync(me.Id, "spj", "u", "again", default)).Code);
        Assert.Empty(h.Gw.Logins);                                         // never reached the NAS
        Assert.False(h.Cache.Brake.IsHeld("spj", out _, out _));          // the NAS is not paused for everyone
        Assert.Equal("bad_credentials", (await h.Svc().CheckCredentialAsync(other.Id, "spj", "u", "x", default)).Code);
        Assert.Single(h.Gw.Logins);                                        // the other user still gets through
        h.Gw.OnAuth = null;
        Assert.Equal("ok", (await h.Svc().CheckCredentialAsync(me.Id, "krw", "u", "x", default)).Code);   // other NAS: not paused
    }

    [Fact]
    public void A_user_paused_on_one_nas_is_not_paused_on_another_and_the_pause_ends()
    {
        var clock = new ManualClock();
        var brake = new NasLoginBrake(clock);
        for (var i = 0; i < brake.Options.MaxFailures; i++) brake.RecordFailure("spj", NasFailure.Other, "u1");
        Assert.True(brake.IsActorHeld("spj", "u1"));
        Assert.False(brake.IsActorHeld("krw", "u1"));
        Assert.False(brake.IsActorHeld("spj", "u2"));
        clock.Advance(NasLoginBrake.HoldFor + TimeSpan.FromSeconds(1));
        Assert.False(brake.IsActorHeld("spj", "u1"));
    }

    [Fact]
    public async Task Status_shows_paused_for_the_paused_user_only()
    {
        using var h = new NasHarness();
        var me = await StoredUser(h, "99103");
        var other = await StoredUser(h, "99104");
        for (var i = 0; i < h.Cache.Brake.Options.MaxFailures; i++) h.Cache.Brake.RecordFailure("spj", NasFailure.Other, me.ToString());

        Assert.Equal(SiteStates.Held, await State(h, me, "spj"));
        Assert.Equal(SiteStates.Unchecked, await State(h, other, "spj"));
    }

    [Fact]
    public void Credential_limit_is_a_sliding_5_per_10_minutes()
    {
        var o = IPop.Api.Endpoints.FileCredentialLimits.Options();
        Assert.Equal((5, TimeSpan.FromMinutes(10), 10, 0), (o.PermitLimit, o.Window, o.SegmentsPerWindow, o.QueueLimit));
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext
        {
            User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim("nik", "1")], "t")),
        };
        var p = IPop.Api.Endpoints.FileCredentialLimits.Partition(http);
        using var limiter = p.Factory(p.PartitionKey);
        Assert.IsType<System.Threading.RateLimiting.SlidingWindowRateLimiter>(limiter);
    }

    [Fact]
    public void No_burst_across_a_window_boundary()
    {
        // Same rule, the test moves the window: 5 attempts late in the first window, then one just after the boundary.
        // A fixed window would allow 5 more there; the sliding window refuses until those 5 slide out.
        var options = IPop.Api.Endpoints.FileCredentialLimits.Options(TimeSpan.FromMilliseconds(10));
        options.AutoReplenishment = false;
        using var limiter = new System.Threading.RateLimiting.SlidingWindowRateLimiter(options);
        void Slide(int segments)
        {
            for (var i = 0; i < segments; i++)
            {
                // The limiter ignores a step sooner than one segment, measured with Stopwatch. A sleep can be shorter
                // than that on the same clock (CI runs the evening tests under libfaketime).
                var last = System.Diagnostics.Stopwatch.GetTimestamp();
                SpinWait.SpinUntil(() => System.Diagnostics.Stopwatch.GetElapsedTime(last) >= limiter.ReplenishmentPeriod);
                Assert.True(limiter.TryReplenish());
            }
        }

        Slide(options.SegmentsPerWindow - 1);
        for (var i = 0; i < IPop.Api.Endpoints.FileCredentialLimits.PermitLimit; i++) Assert.True(limiter.AttemptAcquire().IsAcquired);
        Slide(2);                                              // over the boundary
        Assert.False(limiter.AttemptAcquire().IsAcquired);
        Slide(options.SegmentsPerWindow - 3);
        Assert.False(limiter.AttemptAcquire().IsAcquired);     // one segment before those 5 slide out
        Slide(1);
        Assert.True(limiter.AttemptAcquire().IsAcquired);
    }

    [Fact]
    public async Task A_database_error_in_the_check_is_not_reported_as_a_nas_not_answering()
    {
        using var h = new NasHarness();
        var userId = (await Task.FromResult(h.Tdb.AddUser("99105"))).Id;
        // A context on an empty database: the credential lookup fails with a database error.
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        conn.Open();
        var broken = new IPop.Infrastructure.Persistence.IPopDbContext(
            new DbContextOptionsBuilder<IPop.Infrastructure.Persistence.IPopDbContext>().UseSqlite(conn).Options);
        var svc = new FileAccessService(broken, h.Gw, h.Protector, h.Cfg, h.Log, h.Cache);

        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => svc.CheckSiteAsync(userId, "spj", default));
        Assert.False(h.Cache.TryGetOutcome(userId, "spj", out _, out _));   // no false "Not answering"
    }
}
