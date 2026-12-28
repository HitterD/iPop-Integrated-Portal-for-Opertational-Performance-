using System.Security.Claims;
using IPop.Api.Endpoints;
using IPop.Application.Files;
using IPop.Infrastructure.Attachments;
using IPop.Infrastructure.Files;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace IPop.Tests.NasConnect;

/// BIGIS #55 C/D: iPop stops feeding DSM Auto Block. Per-NAS brake, per-user credential limit,
/// service-account negative cache, and a pause before stored-credential sign-ins.
public class NasBrakeTests
{
    private static async Task<Guid> StoredUser(NasHarness h, string nik, string server = "spj")
    {
        var user = h.Tdb.AddUser(nik);
        var saved = h.Gw.OnAuth;
        h.Gw.OnAuth = null;
        await h.Svc().SetCredentialAsync(user.Id, server, "u" + nik, "pw", default);
        h.Gw.OnAuth = saved;
        h.Cache.Remove(user.Id, server);
        return user.Id;
    }

    [Fact]
    public async Task Refusals_from_several_users_reaching_the_ceiling_hold_the_nas_without_touching_it()
    {
        var clock = new ManualClock();
        using var h = new NasHarness(new SynologySessionCache(clock));
        var max = h.Cache.Brake.Options.MaxFailures;            // 6 by default
        var users = new List<Guid>();
        for (var i = 0; i <= max; i++) users.Add(await StoredUser(h, "9610" + i));
        h.Gw.Logins.Clear();
        h.Gw.OnAuth = (_, _, _, _) => throw FakeNasGateway.Refused(400);

        for (var i = 0; i < max; i++)
            await Assert.ThrowsAsync<SynoException>(() => h.Svc().ListSharesAsync(users[i], "spj", default));
        var held = await Assert.ThrowsAsync<SynoException>(() => h.Svc().ListSharesAsync(users[max], "spj", default));

        Assert.Equal(max, h.Gw.AuthCalls);                  // the next one never reached the NAS
        Assert.Equal(NasFailure.Held, held.Failure);
        Assert.False(held.IsAuthFailure);
        await using (var v = h.Tdb.Verify())                  // the held user's password was not judged
            Assert.False(v.SynologyCredentials.Single(x => x.UserId == users[max]).IsInvalid);

        // Other NAS are not affected.
        h.Gw.OnAuth = null;
        Assert.Equal("ok", (await h.Svc().CheckCredentialAsync(users[max], "krw", "a", "b", default)).Code);

        // The hold ends by itself.
        clock.Advance(NasLoginBrake.HoldFor + TimeSpan.FromSeconds(1));
        Assert.NotEmpty(await h.Svc().ListSharesAsync(users[max], "spj", default));
    }

    [Fact]
    public async Task One_ip_block_stops_all_sign_ins_to_that_nas_and_connect_all_skips_it()
    {
        var clock = new ManualClock();
        using var h = new NasHarness(new SynologySessionCache(clock));
        var a = h.Tdb.AddUser("96201");
        var b = h.Tdb.AddUser("96202");
        h.Gw.OnAuth = (server, _, _, _) => server == "spj" ? throw FakeNasGateway.Refused(407) : Task.FromResult("sid");

        await h.Svc().ConnectAllAsync(a.Id, "alice", "pw", default);
        h.Gw.Logins.Clear();
        var second = (await h.Svc().ConnectAllAsync(b.Id, "bob", "pw", default)).ToDictionary(r => r.Server);

        Assert.DoesNotContain(h.Gw.Logins, l => l.Server == "spj");
        Assert.Equal(3, h.Gw.AuthCalls);                     // krw, jtb, smg still tried once each
        Assert.Equal(("blocked", "ip_blocked"), (second["spj"].Status, second["spj"].Code));

        clock.Advance(NasLoginBrake.HoldFor + TimeSpan.FromMinutes(1));
        Assert.True(h.Cache.Brake.IsHeld("spj", out _, out _));   // a block holds longer than a plain hold
        clock.Advance(NasLoginBrake.BlockedHoldFor);
        Assert.False(h.Cache.Brake.IsHeld("spj", out _, out _));
    }

    [Fact]
    public void Failures_outside_the_window_and_outages_do_not_trip_the_brake()
    {
        var clock = new ManualClock();
        var brake = new NasLoginBrake(clock);
        for (var i = 0; i < 5; i++) brake.RecordFailure("krw", NasFailure.BadCredentials, "a" + i);
        clock.Advance(NasLoginBrake.Window + TimeSpan.FromSeconds(1));
        brake.RecordFailure("krw", NasFailure.BadCredentials, "c");
        for (var i = 0; i < 10; i++) brake.RecordFailure("krw", NasFailure.Unreachable, "u" + i);

        Assert.False(brake.IsHeld("krw", out _, out _));
        Assert.Equal(1, brake.RecentFailures("krw"));
    }

    [Fact]
    public async Task Wrong_service_password_is_not_retried_on_every_download()
    {
        var clock = new ManualClock();
        using var h = new NasHarness(new SynologySessionCache(clock), new()
        {
            ["Synology:ServiceAccount:Username"] = "svc",
            ["Synology:ServiceAccount:Password"] = "wrong",
            ["Synology:ServiceAccount:Server"] = "ict",
        });
        h.Gw.OnAuth = (_, _, _, _) => throw FakeNasGateway.Refused(400);

        for (var i = 0; i < 5; i++)
            await Assert.ThrowsAsync<SynoException>(() => h.Svc().DownloadAsServiceAsync("/chat/a.png", default));
        Assert.Equal(1, h.Gw.AuthCalls);

        clock.Advance(SynologySessionCache.ServiceFailureFor + TimeSpan.FromSeconds(1));
        h.Gw.OnAuth = null;
        await using var s = await h.Svc().DownloadAsServiceAsync("/chat/a.png", default);
        Assert.Equal(2, h.Gw.AuthCalls);
    }

    [Fact]
    public async Task Attachment_session_remembers_a_refused_sign_in()
    {
        var clock = new ManualClock();
        var gw = new FakeNasGateway { OnAuth = (_, _, _, _) => throw FakeNasGateway.Refused(400) };
        var session = new AttachmentSession(new SynologySessionCache(clock), clock: clock);
        var opt = new AttachmentOptions { Server = "ict", Username = "svc", Password = "wrong" };

        for (var i = 0; i < 4; i++)
            await Assert.ThrowsAsync<SynoException>(() => session.GetAsync(gw, opt, refresh: false, default));
        Assert.Equal(1, gw.AuthCalls);

        clock.Advance(SynologySessionCache.ServiceFailureFor + TimeSpan.FromSeconds(1));
        gw.OnAuth = null;
        Assert.Equal("sid-ict", await session.GetAsync(gw, opt, refresh: false, default));
    }

    /// The pause runs on the injected clock, so nothing here depends on how busy the machine is.
    [Fact]
    public async Task Stored_sign_ins_wait_a_random_pause_interactive_ones_do_not()
    {
        var max = TimeSpan.FromDays(20);          // a random pick below 1 ms is no pause; out of 400 ms that was 1 in 400
        var clock = new FakeTimeProvider();
        using var h = new NasHarness(new SynologySessionCache(clock, maxLoginJitter: max));
        var userId = await StoredUser(h, "96301");
        var guard = TimeSpan.FromSeconds(30);              // only stops a hung test; never part of the check

        // Zero jitter by default: the pause is already over.
        Assert.True(new SynologySessionCache(clock).LoginJitterAsync(default).IsCompleted);

        // The pause is a timer on the clock: still waiting until the clock reaches it, never longer than max.
        var paused = 0;
        for (var i = 0; i < 8; i++)
        {
            var wait = h.Cache.LoginJitterAsync(default);
            if (!wait.IsCompleted) paused++;
            clock.Advance(max);
            await wait.WaitAsync(guard);
        }
        Assert.True(paused > 0);                           // a random pause is not zero

        // An interactive sign-in (typed password) answers without the clock moving.
        var checkedOk = await h.Svc().CheckCredentialAsync(userId, "spj", "a", "b", default).WaitAsync(guard);
        Assert.Equal("ok", checkedOk.Code);

        // A stored sign-in goes through the pause while another one is under way: it reaches the NAS only after the clock moves.
        h.Cache.Remove(userId, "spj");
        h.Cache.BeginStoredSignIn("spj");
        h.Gw.Logins.Clear();
        var before = h.Gw.AuthCalls;
        var listing = h.Svc().ListSharesAsync(userId, "spj", default);
        Assert.Equal(before, h.Gw.AuthCalls);              // the clock has not moved: the NAS is not touched
        while (!listing.IsCompleted)
        {
            clock.Advance(max);
            await Task.WhenAny(listing, Task.Delay(5));    // lets the sign-in go on; liveness only
        }
        await listing.WaitAsync(guard);
        Assert.Equal(before + 1, h.Gw.AuthCalls);
    }

    private static HttpContext As(string nik)
    {
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("nik", nik)], "test")) };
        return http;
    }

    [Fact]
    public void Credential_checks_are_capped_per_user()
    {
        var a = FileCredentialLimits.Partition(As("1001"));
        var b = FileCredentialLimits.Partition(As("1002"));
        using var limiterA = a.Factory(a.PartitionKey);
        using var limiterB = b.Factory(b.PartitionKey);

        for (var i = 0; i < FileCredentialLimits.PermitLimit; i++)
            Assert.True(limiterA.AttemptAcquire().IsAcquired);
        Assert.False(limiterA.AttemptAcquire().IsAcquired);
        Assert.True(limiterB.AttemptAcquire().IsAcquired);     // another user is not affected
        Assert.NotEqual(a.PartitionKey, b.PartitionKey);
    }

    [Fact]
    public void Both_credential_endpoints_use_the_limit_and_the_api_registers_it()
    {
        var root = NotifierLinkTests.RepoRoot();
        var endpoints = File.ReadAllText(Path.Combine(root, "src", "IPop.Api", "Endpoints", "FileEndpoints.cs"));
        var program = File.ReadAllText(Path.Combine(root, "src", "IPop.Api", "Program.cs"));

        Assert.Equal(2, endpoints.Split("RequireRateLimiting(FileCredentialLimits.Policy)").Length - 1);
        Assert.Contains("AddPolicy(IPop.Api.Endpoints.FileCredentialLimits.Policy", program);
        Assert.Contains("new SynologySessionCache(maxLoginJitter:", program);
    }
}
