using System.Security.Claims;
using IPop.Api.Endpoints;
using IPop.Application.Files;
using IPop.Infrastructure.Attachments;
using IPop.Infrastructure.Files;
using Microsoft.AspNetCore.Http;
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
    public async Task Three_refusals_from_different_users_hold_the_nas_without_touching_it()
    {
        var clock = new ManualClock();
        using var h = new NasHarness(new SynologySessionCache(clock));
        var users = new List<Guid>();
        for (var i = 0; i < 4; i++) users.Add(await StoredUser(h, "9610" + i));
        h.Gw.Logins.Clear();
        h.Gw.OnAuth = (_, _, _, _) => throw FakeNasGateway.Refused(400);

        for (var i = 0; i < 3; i++)
            await Assert.ThrowsAsync<SynoException>(() => h.Svc().ListSharesAsync(users[i], "spj", default));
        var held = await Assert.ThrowsAsync<SynoException>(() => h.Svc().ListSharesAsync(users[3], "spj", default));

        Assert.Equal(3, h.Gw.AuthCalls);                    // the fourth never reached the NAS
        Assert.Equal(NasFailure.Held, held.Failure);
        Assert.False(held.IsAuthFailure);
        await using (var v = h.Tdb.Verify())                  // the held user's password was not judged
            Assert.False(v.SynologyCredentials.Single(x => x.UserId == users[3]).IsInvalid);

        // Other NAS are not affected.
        h.Gw.OnAuth = null;
        Assert.Equal("ok", (await h.Svc().CheckCredentialAsync(users[3], "krw", "a", "b", default)).Code);

        // The hold ends by itself.
        clock.Advance(NasLoginBrake.HoldFor + TimeSpan.FromSeconds(1));
        Assert.NotEmpty(await h.Svc().ListSharesAsync(users[3], "spj", default));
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
        brake.RecordFailure("krw", NasFailure.BadCredentials, "a", interactive: false);
        brake.RecordFailure("krw", NasFailure.BadCredentials, "b", interactive: false);
        clock.Advance(NasLoginBrake.Window + TimeSpan.FromSeconds(1));
        brake.RecordFailure("krw", NasFailure.BadCredentials, "c", interactive: false);
        for (var i = 0; i < 10; i++) brake.RecordFailure("krw", NasFailure.Unreachable, "u" + i, interactive: false);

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

    [Fact]
    public async Task Stored_sign_ins_wait_a_random_pause_interactive_ones_do_not()
    {
        using var h = new NasHarness(new SynologySessionCache(maxLoginJitter: TimeSpan.FromMilliseconds(400)));
        var userId = await StoredUser(h, "96301");
        var started = DateTime.UtcNow;
        h.Gw.OnAuth = (_, _, _, _) => { started = DateTime.UtcNow; return Task.FromResult("sid"); };

        var calls = new List<TimeSpan>();
        for (var i = 0; i < 8; i++)
        {
            h.Cache.Remove(userId, "spj");
            var t0 = DateTime.UtcNow;
            await h.Svc().ListSharesAsync(userId, "spj", default);
            calls.Add(started - t0);
        }

        Assert.All(calls, d => Assert.True(d < TimeSpan.FromMilliseconds(1000)));
        Assert.Contains(calls, d => d > TimeSpan.FromMilliseconds(20));    // some pause happened
        Assert.True(new SynologySessionCache().LoginJitterAsync(default).IsCompleted);   // zero by default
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
