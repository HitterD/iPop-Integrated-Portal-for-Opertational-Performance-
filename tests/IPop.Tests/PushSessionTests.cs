using System.Net;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Auth;
using IPop.Core.Entities;
using IPop.Infrastructure.Auth;
using IPop.Infrastructure.Notifications.Push;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Audit 2026-12-23, S7 + owner 2026-12-23: a device gets a push only while the sign-in it registered with is alive.
public class PushSessionTests
{
    private sealed class Web : IWebPushTransport
    {
        public readonly List<PushPayload> Sent = [];
        public bool IsConfigured => true;
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, string json, TimeSpan ttl, bool urgent, string? topic, CancellationToken ct)
        { Sent.Add(JsonSerializer.Deserialize<PushPayload>(json, PushDispatcher.Json)!); return Task.FromResult(PushSendOutcome.Accepted); }
    }

    private sealed class Phone : INativePushTransport
    {
        public int Sent;
        public bool IsConfigured => true;
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, PushPayload payload, TimeSpan ttl, bool urgent, CancellationToken ct)
        { Sent++; return Task.FromResult(PushSendOutcome.Accepted); }
    }

    private static readonly DateTime Now = DateTime.UtcNow;

    private static PushSubscription Device(TestDb t, Guid user, Guid? family, bool phone = false, DateTime? seen = null, string label = "Chrome · Windows")
    {
        var s = new PushSubscription { Id = Guid.NewGuid(), UserId = user, SessionFamilyId = family, P256dh = "p", Auth = "a", Label = phone ? NativePush.Label : label,
            Endpoint = phone ? NativePush.EndpointOf(Guid.NewGuid().ToString("N")) : $"https://fcm.googleapis.com/fcm/send/{Guid.NewGuid():N}", CreatedAt = seen ?? Now, LastSeenAt = seen ?? Now };
        t.Db.PushSubscriptions.Add(s);
        t.Db.SaveChanges();
        return s;
    }

    /// One "test" push to the user: how many browsers and phones got it, and the TabCheck of the browser one.
    private static async Task<(int Web, int Phone, string? Check)> Push(TestDb t, Guid user, DateTime? at = null)
    {
        var (web, phone) = (new Web(), new Phone());
        using (var db = t.Verify()) await new PushQueue().EnqueueAsync(db, "test", null, default, [user]);
        await t.Verify().PushJobs.Where(j => j.ExpandedAt == null).ExecuteUpdateAsync(s => s.SetProperty(j => j.CreatedAt, at ?? Now).SetProperty(j => j.NextAttemptAt, at ?? Now));
        await new PushDispatcher(t.Verify(), web, new EphemeralDataProtectionProvider(), NullLogger<PushDispatcher>.Instance, null, phone).ProcessAsync(at ?? Now, default);
        return (web.Sent.Count, phone.Sent, web.Sent.FirstOrDefault()?.TabCheck);
    }

    private static Task Session(TestDb t, Guid family, Action<AuthSession> change)
    {
        var db = t.Verify();
        change(db.AuthSessions.Single(s => s.FamilyId == family));
        return db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Keep_me_signed_in_gets_push_with_iPop_closed_until_the_sign_in_is_over(bool phone)
    {
        using var t = new TestDb();
        var u = t.AddUser("U");
        var family = t.SignIn(u.Id, at: Now.AddDays(-60));
        Device(t, u.Id, family, phone, seen: Now.AddDays(-60));
        Assert.Equal(1, phone ? (await Push(t, u.Id)).Phone : (await Push(t, u.Id)).Web);

        await Session(t, family, s => s.ExpiresAt = Now.AddMinutes(-1));        // 90 days without iPop
        Assert.Equal((0, 0, null), await Push(t, u.Id));
        Assert.Equal(1, t.Verify().PushSubscriptions.Count());                  // the row waits for the next sign-in
    }

    [Theory]
    [InlineData("revoked", false)]
    [InlineData("revoked", true)]
    [InlineData("locked", false)]
    [InlineData("locked", true)]
    [InlineData("deactivated", false)]
    public async Task Revoked_locked_and_deactivated_get_nothing(string why, bool phone)
    {
        using var t = new TestDb();
        var u = t.AddUser("U");
        var family = t.SignIn(u.Id);
        Device(t, u.Id, family, phone);
        if (why == "revoked") await Session(t, family, s => s.RevokedAt = Now);
        else
        {
            var db = t.Verify();
            var row = db.Users.Single(x => x.Id == u.Id);
            if (why == "locked") row.LockedUntil = new DateTime(9999, 1, 1, 0, 0, 0, DateTimeKind.Utc); else row.IsActive = false;
            db.SaveChanges();
        }
        Assert.Equal((0, 0, null), await Push(t, u.Id));
    }

    [Fact]
    public async Task The_short_lock_after_wrong_passwords_stops_nobody()
    {
        using var t = new TestDb();
        var u = t.AddUser("U");
        Device(t, u.Id, t.SignIn(u.Id));
        await t.Verify().Users.ExecuteUpdateAsync(s => s.SetProperty(x => x.LockedUntil, Now.AddMinutes(15)));
        Assert.Equal(1, (await Push(t, u.Id)).Web);
    }

    [Fact]
    public async Task Revoking_one_device_leaves_the_others()
    {
        using var t = new TestDb();
        var u = t.AddUser("U");
        var (lost, kept) = (t.SignIn(u.Id), t.SignIn(u.Id));
        Device(t, u.Id, lost, phone: true);
        Device(t, u.Id, kept);
        await Session(t, lost, s => s.RevokedAt = Now);
        Assert.Equal((1, 0, null), await Push(t, u.Id));
    }

    [Fact]
    public async Task A_signed_out_phone_app_does_not_silence_the_phones_browser()
    {
        using var t = new TestDb();
        var u = t.AddUser("U");
        var (app, browser) = (t.SignIn(u.Id), t.SignIn(u.Id));
        Device(t, u.Id, app, phone: true);
        Device(t, u.Id, browser, label: "Chrome · Android");
        Assert.Equal((0, 1, null), await Push(t, u.Id));
        await Session(t, app, s => s.RevokedAt = Now);
        Assert.Equal((1, 0, null), await Push(t, u.Id));
    }

    [Fact]
    public async Task A_push_already_queued_is_dropped_when_the_session_ends_first()
    {
        using var t = new TestDb();
        var u = t.AddUser("U");
        var family = t.SignIn(u.Id);
        Device(t, u.Id, family);
        using (var db = t.Verify()) await new PushQueue().EnqueueAsync(db, "test", null, default, [u.Id]);
        var web = new Web();
        PushDispatcher New() => new(t.Verify(), web, new EphemeralDataProtectionProvider(), NullLogger<PushDispatcher>.Instance);
        await New().ExpandDueJobsAsync(DateTime.UtcNow, default);
        Assert.Single(t.Verify().PushDeliveries);
        await Session(t, family, s => s.RevokedAt = Now);
        await New().SendDueAsync(DateTime.UtcNow, default);
        Assert.Empty(web.Sent);
        Assert.Equal((PushDispatcher.Status.Suppressed, "signed-out"), t.Verify().PushDeliveries.Select(x => new { x.Status, x.Code }).AsEnumerable().Select(x => (x.Status, x.Code!)).Single());
    }

    /// Rows from before the deploy have no sign-in recorded. They must keep working, but not for someone locked or signed out everywhere.
    [Fact]
    public async Task Devices_registered_before_the_deploy_keep_their_push()
    {
        using var t = new TestDb();
        var u = t.AddUser("U");
        var family = t.SignIn(u.Id);
        Device(t, u.Id, null, seen: Now.AddDays(-40));
        Assert.Equal((1, 0, null), await Push(t, u.Id));
        await Session(t, family, s => s.RevokedAt = Now);
        Assert.Equal((0, 0, null), await Push(t, u.Id));
    }

    // ── Without "Keep me signed in" ──

    [Fact]
    public async Task Closing_the_tab_stops_push_after_fifteen_minutes_and_coming_back_undoes_it()
    {
        using var t = new TestDb();
        var u = t.AddUser("U");
        var family = t.SignIn(u.Id, untilTabCloses: true);
        Device(t, u.Id, family);
        async Task<int> At(int minutes) => (await Push(t, u.Id, Now.AddMinutes(minutes))).Web;

        await PushSessions.ReportTabAsync(t.Verify(), family, open: false, Now, default);
        Assert.Equal(1, await At(14));                                          // a reload or a slip
        Assert.Equal(0, await At(15));
        await PushSessions.ReportTabAsync(t.Verify(), family, open: true, Now, default);
        Assert.Equal(1, await At(16));
    }

    [Fact]
    public async Task A_sleeping_tab_is_never_taken_for_a_closed_one()
    {
        using var t = new TestDb();
        var u = t.AddUser("U");
        var family = t.SignIn(u.Id, untilTabCloses: true);
        Device(t, u.Id, family);
        Assert.Equal((1, 0, null), await Push(t, u.Id, Now.AddMinutes(15)));
        Assert.Equal((1, 0, "report"), await Push(t, u.Id, Now.AddHours(11)));  // still sent; the worker is asked if the tab is there
        Assert.Equal((1, 0, "require"), await Push(t, u.Id, Now.AddMinutes(1) + PushSessions.BrowserSilentLimit!.Value)); // still sent; shown only if it is

        // The worker saw the (frozen) tab: that counts as a sign of life.
        var delivery = t.Verify().PushDeliveries.OrderByDescending(d => d.CreatedAt).First();
        await PushSessions.ReportDeliveryAsync(t.Verify(), delivery.Id, open: true, gone: false, Now.AddHours(12), default);
        Assert.Equal((1, 0, null), await Push(t, u.Id, Now.AddHours(12).AddMinutes(5)));
    }

    [Fact]
    public async Task No_tab_ends_the_sign_ins_push_only_after_the_silent_limit()
    {
        using var t = new TestDb();
        var u = t.AddUser("U");
        Device(t, u.Id, t.SignIn(u.Id, untilTabCloses: true));
        async Task NoTab(DateTime at) => await PushSessions.ReportDeliveryAsync(t.Verify(), t.Verify().PushDeliveries.OrderByDescending(d => d.CreatedAt).First().Id, false, false, at, default);

        await Push(t, u.Id, Now.AddHours(1));
        await NoTab(Now.AddHours(1));                                           // maybe discarded to save memory: not "closed"
        Assert.Equal(1, (await Push(t, u.Id, Now.AddHours(2))).Web);
        await Push(t, u.Id, Now.AddHours(13));
        await NoTab(Now.AddHours(13));
        Assert.Equal(0, (await Push(t, u.Id, Now.AddHours(13).AddMinutes(1))).Web);
    }

    /// Crash, power cut or a browser closed too fast to say so: the next push after the restart finds out.
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]                                                      // "Keep me signed in" is never ended by it
    public async Task A_restarted_browser_ends_it_at_once(bool untilTabCloses, int after)
    {
        using var t = new TestDb();
        var u = t.AddUser("U");
        Device(t, u.Id, t.SignIn(u.Id, untilTabCloses));
        await Push(t, u.Id, Now.AddHours(1));
        await PushSessions.ReportDeliveryAsync(t.Verify(), t.Verify().PushDeliveries.Single().Id, open: false, gone: true, Now.AddHours(1), default);
        Assert.Equal(after, (await Push(t, u.Id, Now.AddHours(1).AddMinutes(1))).Web);
    }

    [Fact]
    public async Task The_android_app_keeps_its_push_until_the_sign_in_is_over()
    {
        using var t = new TestDb();
        var u = t.AddUser("U");
        var family = t.SignIn(u.Id, untilTabCloses: true);
        Device(t, u.Id, family, phone: true);
        await PushSessions.ReportTabAsync(t.Verify(), family, open: false, Now, default);    // its web view went away with the app
        Assert.Equal(1, (await Push(t, u.Id, Now.AddHours(13))).Phone);
        Assert.Equal(1, (await Push(t, u.Id, Now.AddDays(89))).Phone);
        Assert.Equal(0, (await Push(t, u.Id, Now.AddDays(91))).Phone);
        await Session(t, family, s => s.RevokedAt = Now);                                     // signed out, or revoked by an admin
        Assert.Equal(0, (await Push(t, u.Id, Now.AddHours(1))).Phone);
    }

    /// Browser and Android limits are two values; changing one must not move the other.
    [Fact]
    public void The_two_silent_limits_as_proposed()
    {
        Assert.Equal(TimeSpan.FromHours(12), PushSessions.BrowserSilentLimit);
        Assert.Null(PushSessions.AndroidSilentLimit);
    }

    // ── The choice travels with the sign-in ──

    [Fact]
    public async Task Refresh_keeps_or_updates_the_choice_and_clears_closed()
    {
        using var t = new TestDb();
        t.AddUser("U");
        var tokens = new JwtTokenService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Key"] = new string('k', 64) }).Build());
        AuthWorkflow Wf() => new(t.Verify(), new Argon2PasswordHasher(), tokens);
        AuthSession Live() => t.Verify().AuthSessions.Single(s => s.RevokedAt == null);

        var login = (await Wf().LoginAsync(new LoginRequest("U", "1234", "dev", KeepSignedIn: false), null, default)).Item1!;
        Assert.True(Live().UntilTabCloses);
        await PushSessions.ReportTabAsync(t.Verify(), Live().FamilyId!.Value, false, Now, default);
        Assert.NotNull(Live().TabClosedAt);
        var second = (await Wf().RefreshAsync(new RefreshRequest(login.RefreshToken), null, default)).Item1!;       // a page from before the deploy
        Assert.True(Live().UntilTabCloses);
        Assert.Null(Live().TabClosedAt);
        await Wf().RefreshAsync(new RefreshRequest(second.RefreshToken, KeepSignedIn: true), null, default);
        Assert.False(Live().UntilTabCloses);
    }

    [Fact]
    public async Task Notifier_sign_ins_and_Keep_me_signed_in_ignore_a_tab_report()
    {
        using var t = new TestDb();
        var u = t.AddUser("U");
        var family = t.SignIn(u.Id);
        Device(t, u.Id, family);
        await PushSessions.ReportTabAsync(t.Verify(), family, open: false, Now.AddHours(-1), default);
        Assert.Null(t.Verify().AuthSessions.Single().TabClosedAt);
        Assert.Equal((1, 0, null), await Push(t, u.Id, Now.AddHours(20)));
    }

    /// Everyone behind the proxy has a quota of their own; a header from anywhere else is not believed.
    [Theory]
    [InlineData("127.0.0.1", HttpStatusCode.NoContent)]
    [InlineData("10.9.9.9", HttpStatusCode.TooManyRequests)]
    public async Task Tab_reports_are_limited_per_client_and_never_block_a_call_decline(string trustedProxy, HttpStatusCode otherClient)
    {
        using var t = new TestDb();
        await using var host = await AndroidReleaseHost.StartAsync(t, trustedProxy: trustedProxy, actionsPerMinute: 1);
        async Task<HttpStatusCode> Tab(string client)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/push/tab") { Content = new StringContent(JsonSerializer.Serialize(new { session = Guid.NewGuid(), open = false })) };
            req.Headers.Add("X-Forwarded-For", client);
            return (await host.Client.SendAsync(req)).StatusCode;
        }
        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.NoContent, await Tab("192.168.5.10"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Tab("192.168.5.10"));
        Assert.Equal(otherClient, await Tab("192.168.5.11"));
        // The tab quota is used up; Decline has its own (one a minute in this host), so it is answered, not limited.
        var decline = await host.Send(HttpMethod.Post, "/api/push/call-action", body: new { token = "x", action = "other" });
        Assert.Equal(HttpStatusCode.BadRequest, decline.StatusCode);
    }

    /// Registering records the sign-in of the token, and /tab answers the same whatever it is given.
    [Fact]
    public async Task Routes_record_the_session_and_accept_the_unload_report_without_a_token()
    {
        using var t = new TestDb();
        var u = t.AddUser("U");
        var (old, family) = (t.SignIn(u.Id), t.SignIn(u.Id, untilTabCloses: true));
        const string ep = "https://fcm.googleapis.com/fcm/send/x";
        t.Db.PushSubscriptions.Add(new PushSubscription { Id = Guid.NewGuid(), UserId = u.Id, Endpoint = ep, SessionFamilyId = old, P256dh = "p", Auth = "a", CreatedAt = Now, LastSeenAt = Now });
        t.Db.SaveChanges();
        await using var host = await AndroidReleaseHost.StartAsync(t, new PushOptions { VapidPublicKey = "p", VapidPrivateKey = "k" });
        var res = await host.Send(HttpMethod.Post, "/api/push/subscriptions", AndroidReleaseHost.Token("U", family: family), new { endpoint = ep, p256dh = "k", auth = "a" });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(family, t.Verify().PushSubscriptions.Single().SessionFamilyId);

        async Task<HttpStatusCode> Tab(string body) => (await host.Client.PostAsync("/api/push/tab", new StringContent(body))).StatusCode;   // text/plain, like sendBeacon
        Assert.Equal(HttpStatusCode.NoContent, await Tab(JsonSerializer.Serialize(new { session = family, open = false })));
        Assert.NotNull(t.Verify().AuthSessions.Single(s => s.FamilyId == family).TabClosedAt);
        Assert.Null(t.Verify().AuthSessions.Single(s => s.FamilyId == old).TabClosedAt);
        Assert.Equal(HttpStatusCode.NoContent, await Tab(JsonSerializer.Serialize(new { session = Guid.NewGuid(), open = false })));
        Assert.Equal(HttpStatusCode.BadRequest, await Tab("not json"));
        Assert.Equal(HttpStatusCode.BadRequest, await Tab(new string(' ', 300)));
    }
}
