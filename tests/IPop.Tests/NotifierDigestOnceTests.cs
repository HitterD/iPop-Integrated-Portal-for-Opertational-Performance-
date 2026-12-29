using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using IPop.Application.Notifications;
using IPop.Application.Notifier;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications.Push;
using IPop.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace IPop.Tests;

/// The 08:00/13:00 summary shows once per PC: a Notifier that shows it takes it over from the browser's push and from an
/// open iPop tab on that PC. An older or stopped Notifier, or one on another PC, changes nothing.
public class NotifierDigestOnceTests
{
    private const string Here = "10.0.0.5", Elsewhere = "10.0.0.9";
    private static readonly string New = NotifierPresence.ShowsDigestFrom.ToString();

    [Theory]
    [InlineData("1.10.0", true)]
    [InlineData("1.10.1", true)]
    [InlineData("1.11.0", true)]
    [InlineData("2.0.0", true)]
    [InlineData("1.9.6", false)]    // compared as numbers, not as text
    [InlineData("1.9.99", false)]
    [InlineData("1.10", false)]     // releases always have three parts
    [InlineData("dev", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ShowsDigest_FromTheAgreedVersion(string? version, bool shows) => Assert.Equal(shows, NotifierPresence.ShowsDigest(version));

    private sealed class Transport : IWebPushTransport
    {
        public List<string?> Labels { get; } = [];
        public bool IsConfigured => true;
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, string json, TimeSpan ttl, bool urgent, string? topic, CancellationToken ct)
        {
            Labels.Add(sub.Label);
            return Task.FromResult(PushSendOutcome.Accepted);
        }
    }

    private static void Pc(TestDb t, Guid user, string? version, string? ip = Here, double minutesAgo = 0.5, string? key = null)
    {
        var at = DateTime.UtcNow.AddMinutes(-minutesAgo);
        t.Db.NotifierDevices.Add(new NotifierDevice { Id = Guid.NewGuid(), UserId = user, DeviceKey = key ?? Guid.NewGuid().ToString("N"), MachineName = "PC", RemoteIp = ip, AppVersion = version, FirstSeenAt = at, LastSeenAt = at });
        t.Db.SaveChanges();
    }

    /// The labels of the browsers that got the push: "Edge" is on the PC at <see cref="Here"/>, "Chrome" elsewhere, plus a phone.
    private static async Task<List<string?>> Push(TestDb t, User user, string kind = "digest")
    {
        t.SignIn(user.Id);
        foreach (var (label, ip) in new[] { ("Edge · Windows", Here), ("Chrome · Windows", Elsewhere), ("Chrome · Android", Here) })
            t.Db.PushSubscriptions.Add(new PushSubscription { Id = Guid.NewGuid(), UserId = user.Id, Endpoint = $"https://fcm.googleapis.com/fcm/send/{Guid.NewGuid():N}", P256dh = "p", Auth = "a",
                Label = label, ClientIp = ip, CreatedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow });
        t.Db.SaveChanges();
        await new PushQueue().EnqueueAsync(t.Verify(), kind, null, default, [user.Id], title: "3 notifications while pop-ups were quiet\nMail 3");
        var push = new Transport();
        await new PushDispatcher(t.Verify(), push, new EphemeralDataProtectionProvider(), NullLogger<PushDispatcher>.Instance).ProcessAsync(DateTime.UtcNow, default);
        return push.Labels.Order().ToList();
    }

    private static readonly string[] Everywhere = ["Chrome · Android", "Chrome · Windows", "Edge · Windows"], NotOnThatPc = ["Chrome · Android", "Chrome · Windows"];

    [Fact]
    public async Task Push_SkipsOnlyTheBrowserOnThePcWhoseNotifierShowsIt()
    {
        using var t = new TestDb();
        var user = t.AddUser("A");
        Pc(t, user.Id, New);
        Assert.Equal(NotOnThatPc, await Push(t, user));
    }

    [Theory]
    [InlineData("1.9.6", 0.5)]   // ignores the summary
    [InlineData(null, 0.5)]      // never said which one it is
    [InlineData("1.10.0", 10)]   // not running
    public async Task Push_StillComes_WhenTheNotifierWouldNotShowIt(string? version, double minutesAgo)
    {
        using var t = new TestDb();
        var user = t.AddUser("A"); var other = t.AddUser("B");
        Pc(t, user.Id, version, minutesAgo: minutesAgo);
        Pc(t, other.Id, New);   // somebody else's
        Assert.Equal(Everywhere, await Push(t, user));
    }

    [Fact]
    public async Task Push_WithAnOldAndANewPc_LooksAtEachPcItself()
    {
        using var t = new TestDb();
        var user = t.AddUser("A");
        Pc(t, user.Id, New, Elsewhere); Pc(t, user.Id, "1.9.6");
        Assert.Equal(["Chrome · Android", "Edge · Windows"], await Push(t, user));
    }

    [Fact]
    public async Task Push_StillComes_WhenItIsNotKnownToBeTheSamePc()
    {
        using var t = new TestDb();
        var user = t.AddUser("A");
        Pc(t, user.Id, New, ip: null);   // chat treats this as the same PC; a summary would be lost
        Assert.Equal(Everywhere, await Push(t, user));
        Assert.True(NotifierPresence.CoversBrowser("Edge · Windows", null, [new NotifierPc(Here, null)]));
        Assert.False(NotifierPresence.CoversDigest("Edge · Windows", null, [new NotifierPc(Here, null)]));
        Assert.True(NotifierPresence.CoversDigest("Edge · Windows", Elsewhere, [new NotifierPc(Here, $"192.168.1.5, {Elsewhere}")]));
    }

    [Theory]
    [InlineData("1.10.0", Here, true, true)]
    [InlineData("1.9.6", Here, true, false)]
    [InlineData("1.10.0", Elsewhere, false, false)]
    public async Task Me_TellsTheTab_WhatTheNotifierOnThisPcDoes(string version, string from, bool online, bool summary)
    {
        using var t = new TestDb();
        var user = t.AddUser("A");
        Pc(t, user.Id, version, Here);
        await using var host = await RemoteAuthHost.StartAsync(t);
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/notifier/me");
        req.Headers.Add("X-Test-Nik", "A");
        req.Headers.Add("X-Forwarded-For", from);
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36");
        var me = await (await host.Client.SendAsync(req)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((online, summary), (me.GetProperty("thisPcOnline").GetBoolean(), me.GetProperty("thisPcShowsSummary").GetBoolean()));
    }

    // ── The open tab ──

    private sealed class Api(HttpStatusCode status, bool summary, bool hangs = false) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public bool Summary { get; set; } = summary;
        public HttpStatusCode Status { get; set; } = status;
        public bool Offline { get; set; }
        /// The answer to the next question waits for this; what it says is decided when it is asked.
        public TaskCompletionSource? Gate { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.RequestUri!.AbsolutePath != "/api/notifier/me") return new(HttpStatusCode.NotFound);
            Calls++;
            if (hangs) await Task.Delay(Timeout.Infinite, ct);
            if (Offline) throw new HttpRequestException("network down");
            var answer = new HttpResponseMessage(Status) { Content = JsonContent.Create(new { thisPcOnline = true, thisPcShowsSummary = Summary }) };
            if (Gate is { } gate) { Gate = null; await gate.Task; }
            return answer;
        }
    }

    private static readonly NotificationDigest Morning = new(DateTime.UtcNow, 3, new Dictionary<string, int> { ["mail"] = 3 });

    private static (BunitContext Ctx, NotificationState Tab, FakeTimeProvider Time) Tab(HttpMessageHandler api)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.Setup<bool>("ipopPush.pageShowsSummary").SetResult(true);   // iPop is in front: the push stays silent
        var (http, time) = (new HttpClient(api) { BaseAddress = new Uri("http://localhost/") }, new FakeTimeProvider(DateTimeOffset.UtcNow));
        return (ctx, new NotificationState(new AuthState(http, ctx.JSInterop.JSRuntime), http, new ToastService(), ctx.JSInterop.JSRuntime, time), time);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true, 0)]                    // the Notifier shows it
    [InlineData(HttpStatusCode.OK, false, 1)]                   // running, but an old one
    [InlineData(HttpStatusCode.InternalServerError, true, 1)]   // no answer: rather twice than not at all
    public async Task Tab_LeavesItToTheNotifierOnThisPc(HttpStatusCode status, bool summary, int banners)
    {
        var (ctx, tab, _) = Tab(new Api(status, summary));
        using var _ctx = ctx;
        await tab.OnDigestAsync(Morning);
        Assert.Equal(banners, tab.ActiveBanners.Count);
    }

    [Fact]
    public async Task Tab_AsksAgain_BecauseTheMorningsAnswerMayBeHoursOld()
    {
        var api = new Api(HttpStatusCode.OK, summary: true);
        var (ctx, tab, time) = Tab(api);
        using var _ctx = ctx;
        await tab.OnDigestAsync(Morning);
        Assert.Empty(tab.ActiveBanners);
        api.Summary = false;                       // the Notifier was closed before lunch
        time.Advance(TimeSpan.FromHours(5));
        await tab.OnDigestAsync(Morning);
        Assert.Single(tab.ActiveBanners);
        Assert.Equal(2, api.Calls);
    }

    [Fact]
    public async Task Tab_AsksAgain_EvenSecondsLater()
    {
        var api = new Api(HttpStatusCode.OK, summary: true);
        var (ctx, tab, time) = Tab(api);
        using var _ctx = ctx;
        await tab.OnDigestAsync(Morning);
        Assert.Empty(tab.ActiveBanners);
        api.Summary = false;                       // closed just before the summary, while iPop is in front
        time.Advance(TimeSpan.FromSeconds(5));
        await tab.OnDigestAsync(Morning);
        Assert.Single(tab.ActiveBanners);
    }

    // ── The app says it is closing ──

    /// A tab on the PC at <see cref="Here"/>, asking the real endpoint as user "A".
    private sealed class FromHere(HttpClient server) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var ask = new HttpRequestMessage(req.Method, req.RequestUri!.PathAndQuery);
            ask.Headers.Add("X-Test-Nik", "A");
            ask.Headers.Add("X-Forwarded-For", Here);
            ask.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36");
            return server.SendAsync(ask, ct);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Offline_GivesThePushAndTheBannerBackAtOnce(bool closed)
    {
        using var t = new TestDb();
        var user = t.AddUser("A");
        Pc(t, user.Id, New, minutesAgo: 0, key: "pc-aaaaaaaa");   // reported a moment ago
        await using var host = await RemoteAuthHost.StartAsync(t);
        var (ctx, tab, _) = Tab(new FromHere(host.Client));
        using var _ctx = ctx;
        await tab.OnDigestAsync(Morning);
        Assert.Empty(tab.ActiveBanners);

        if (closed)
        {
            var bye = new HttpRequestMessage(HttpMethod.Post, "/api/notifier/devices/offline") { Content = JsonContent.Create(new { deviceKey = "pc-aaaaaaaa" }) };
            bye.Headers.Add("X-Test-Nik", "A");
            Assert.Equal(HttpStatusCode.NoContent, (await host.Client.SendAsync(bye)).StatusCode);
        }
        await tab.OnDigestAsync(Morning);
        Assert.Equal(closed ? 1 : 0, tab.ActiveBanners.Count);
        Assert.Equal(closed ? Everywhere : NotOnThatPc, await Push(t, user));
    }

    [Theory]
    [InlineData(false)]   // 503
    [InlineData(true)]    // no network
    public async Task Tab_DoesNotTrustAnOldYes_WhenTheServerCannotBeAsked(bool offline)
    {
        var api = new Api(HttpStatusCode.OK, summary: true);
        var (ctx, tab, time) = Tab(api);
        using var _ctx = ctx;
        await tab.OnDigestAsync(Morning);
        Assert.Empty(tab.ActiveBanners);
        time.Advance(TimeSpan.FromHours(5));
        if (offline) api.Offline = true; else api.Status = HttpStatusCode.ServiceUnavailable;
        // The client's own retries may wait on a clock too: keep it moving until the banner is there.
        var shown = tab.OnDigestAsync(Morning);
        for (var i = 0; i < 200 && !shown.IsCompleted; i++) { time.Advance(TimeSpan.FromMilliseconds(100)); await Task.Delay(5); }
        await shown.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(tab.ActiveBanners);
    }

    private static (NotifierHereProbe Probe, FakeTimeProvider Time, BunitContext Ctx) Probe(Api api)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var (http, time) = (new HttpClient(api) { BaseAddress = new Uri("http://localhost/") }, new FakeTimeProvider(DateTimeOffset.UtcNow));
        return (new NotifierHereProbe(new AuthState(http, ctx.JSInterop.JSRuntime), time), time, ctx);
    }

    [Fact]
    public async Task Probe_WaitsForTheQuestionThatIsAlreadyOnItsWay()
    {
        var api = new Api(HttpStatusCode.OK, summary: true);
        var (probe, time, ctx) = Probe(api);
        using var _ctx = ctx;
        Assert.True(await probe.ShowsSummaryAsync(TimeSpan.FromSeconds(3)));
        time.Advance(TimeSpan.FromHours(5));
        var gate = api.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Summary = false;
        probe.RefreshIfStale();                                            // a notification just before the summary
        var answer = probe.ShowsSummaryAsync(TimeSpan.FromSeconds(3));
        Assert.False(answer.IsCompleted);                                  // not the old yes
        gate.SetResult();
        Assert.False(await answer.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, api.Calls);
    }

    [Fact]
    public async Task Probe_ForgetsAnAnswerForTheAccountBefore()
    {
        var api = new Api(HttpStatusCode.OK, summary: true);
        var (probe, _, ctx) = Probe(api);
        using var _ctx = ctx;
        var gate = api.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = probe.RefreshAsync();
        probe.Reset();                                                     // signed out, somebody else signs in
        api.Summary = false;
        gate.SetResult();
        await old.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(probe.IsHere);
        Assert.False(probe.Settled);                                       // the new account has not been asked yet
        Assert.False(await probe.ShowsSummaryAsync(TimeSpan.FromSeconds(3)));
        Assert.True(probe.IsHere); Assert.True(probe.Settled);
        Assert.Equal(2, api.Calls);
    }

    [Fact]
    public async Task Tab_DoesNotWaitForeverForTheAnswer()
    {
        var (ctx, tab, time) = Tab(new Api(HttpStatusCode.OK, summary: true, hangs: true));
        using var _ctx = ctx;
        var shown = tab.OnDigestAsync(Morning);
        Assert.Empty(tab.ActiveBanners);
        time.Advance(TimeSpan.FromSeconds(3));
        await shown.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(tab.ActiveBanners);
    }
}
