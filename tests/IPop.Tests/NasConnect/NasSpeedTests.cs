using System.Diagnostics;
using Bunit;
using IPop.Application.Files;
using IPop.Application.Search;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Search.Providers;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

namespace IPop.Tests.NasConnect;

/// Files performance findings A4 (random pause), A5 (one site holding up the others) and A6 (Ctrl+K with a NAS down).
/// Nothing here measures the machine: pauses run on a clock only the test moves, and Guard only stops a hung test.
public class NasSpeedTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private static async Task<Guid> StoredUser(NasHarness h, string nik, params string[] servers)
    {
        var user = h.Tdb.AddUser(nik);
        foreach (var s in servers)
        {
            await h.Svc().SetCredentialAsync(user.Id, s, "u" + nik, "pw", default);
            h.Cache.Remove(user.Id, s);
            h.Cache.ForgetOutcome(user.Id, s);
        }
        return user.Id;
    }

    // ── A4: the pause spreads sign-ins that arrive together, and only those ──

    [Fact]
    public async Task People_signing_in_one_after_another_do_not_pause()
    {
        // The clock never moves, so a sign-in that pauses never reaches the NAS.
        using var h = new NasHarness(new SynologySessionCache(new FakeTimeProvider(), maxLoginJitter: TimeSpan.FromSeconds(2)));
        var users = new List<Guid>();
        for (var i = 0; i < 10; i++) users.Add(await StoredUser(h, "9960" + i, "spj"));

        h.Gw.Logins.Clear();

        foreach (var u in users) await h.Svc().ListSharesAsync(u, "spj", default).WaitAsync(Guard);

        Assert.Equal(users.Count, h.Gw.AuthCalls);
    }

    private static SynologyAuth Auth(FakeNasGateway gw, SynologySessionCache cache) => new(gw, cache, NullLogger.Instance);

    [Fact]
    public async Task Sign_ins_that_arrive_together_still_pause_per_nas()
    {
        var max = TimeSpan.FromHours(1);   // on the fake clock: a pause can't end by itself
        var clock = new FakeTimeProvider();
        var cache = new SynologySessionCache(clock, maxLoginJitter: max);
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gw = new FakeNasGateway { OnAuth = (_, _, _, _) => answer.Task };
        Task<string> SignIn(string server) => Auth(gw, cache).LoginAsync(server, "u", "p", Guid.NewGuid(), SynologyAuth.Kind.Stored, default);

        var spj = Enumerable.Range(0, 5).Select(_ => SignIn("spj")).ToList();
        var krw = SignIn("krw");

        Assert.Equal(["krw", "spj"], gw.Logins.Select(l => l.Server).Order());   // the first per NAS goes, four wait
        clock.Advance(max);
        answer.SetResult("sid");
        await Task.WhenAll([.. spj, krw]).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(6, gw.AuthCalls);

        await SignIn("spj").WaitAsync(TimeSpan.FromSeconds(30));   // the rush is over: no pause again
    }

    /// Ends the random pauses one step after the other, on the test's clock.
    private sealed class EvenPauses(FakeTimeProvider clock, TimeSpan step) : TimeProvider
    {
        public readonly List<TimeSpan> Asked = [];
        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Asked.Add(dueTime);
            return clock.CreateTimer(callback, state, step * Asked.Count, period);
        }
    }

    [Fact]
    public async Task A_rush_of_refused_sign_ins_still_stops_before_dsm_auto_block()
    {
        const int people = 40;
        // iPop picks the pauses at random; they are spread over 2 s here, as in the API. The range it picks from is far
        // bigger, because a pick below 1 ms is no pause at all: out of 2 s that happened in 1 run of 50.
        var max = TimeSpan.FromDays(20);
        var spread = TimeSpan.FromSeconds(2);
        var clock = new FakeTimeProvider();
        var pauses = new EvenPauses(clock, spread / people);
        var cache = new SynologySessionCache(pauses, maxLoginJitter: max);
        var gw = new FakeNasGateway { OnAuth = async (_, _, _, _) => { await Task.Delay(TimeSpan.FromMilliseconds(10), clock); throw FakeNasGateway.Refused(400); } };

        // Outside xunit's synchronization context a sign-in goes on inside clock.Advance itself, so every step is
        // finished before the next one, however busy the machine is.
        await Task.Run(async () =>
        {
            // Everyone's page reloads at once after a restart, and the NAS refuses every stored password.
            var rush = Enumerable.Range(0, people).Select(async _ =>
                await Assert.ThrowsAsync<SynoException>(() => Auth(gw, cache).LoginAsync("spj", "u", "p", Guid.NewGuid(), SynologyAuth.Kind.Stored, default))).ToList();
            Assert.Equal(1, gw.AuthCalls);   // the first goes, the others pause
            Assert.Equal(people - 1, pauses.Asked.Count);
            Assert.InRange(pauses.Asked.Max(), max / 2, max);

            for (var t = TimeSpan.Zero; t <= spread; t += TimeSpan.FromMilliseconds(10)) clock.Advance(TimeSpan.FromMilliseconds(10));
            await Task.WhenAll(rush).WaitAsync(Guard);
        });
        output.WriteLine($"{people} refused sign-ins together: {gw.AuthCalls} reached the NAS");

        Assert.True(cache.Brake.IsHeld("spj", out var reason, out var _));
        Assert.Equal(NasFailure.Held, reason);
        Assert.Equal(cache.Brake.Options.MaxFailures, gw.AuthCalls);   // each answer is back before the next goes; DSM blocks at 10
    }

    // ── A5: one site does not hold up the others ──

    /// Each NAS its own transport: only the one that is down has the real 3 s connect limit (see LoopbackNas).
    private sealed class ByPort(int deadPort, HttpMessageHandler works, HttpMessageHandler down) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _works = new(works), _down = new(down);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) =>
            (req.RequestUri!.Port == deadPort ? _down : _works).SendAsync(req, ct);
        protected override void Dispose(bool disposing) { _works.Dispose(); _down.Dispose(); base.Dispose(disposing); }
    }

    /// SPJ works, KRW is down; both behind the real NAS transport.
    private sealed class TwoSites : IDisposable
    {
        public LoopbackNas Spj { get; } = new();
        public LoopbackNas Krw { get; } = new() { Dead = true };
        private readonly HttpClient _http;
        public HttpSynologyGateway Gateway { get; }

        public TwoSites()
        {
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Synology:Servers:spj"] = Spj.Url, ["Synology:Servers:krw"] = Krw.Url,
                ["Synology:CertificatePins:127_0_0_1"] = $"{Spj.Pin};{Krw.Pin}",
            }).Build();
            _http = new HttpClient(new ByPort(new Uri(Krw.Url).Port, LoopbackNas.Transport(cfg, dead: false), LoopbackNas.Transport(cfg, dead: true))) { Timeout = Timeout.InfiniteTimeSpan };
            Gateway = new HttpSynologyGateway(_http, cfg);
        }

        public FileAccessService Svc(NasHarness h) =>
            new(new IPop.Infrastructure.Persistence.IPopDbContext(h.Tdb.Options), Gateway, h.Protector, h.Cfg, h.Log, h.Cache);

        public void Dispose() { _http.Dispose(); Spj.Dispose(); Krw.Dispose(); }
    }

    [Fact]
    public async Task Signing_in_on_all_sites_skips_a_nas_that_just_failed_to_connect()
    {
        using var h = new NasHarness();
        using var nas = new TwoSites();
        var user = h.Tdb.AddUser("99620");
        async Task<Dictionary<string, SiteConnectResult>> Connect()
        {
            var sw = Stopwatch.StartNew();
            var r = await nas.Svc(h).ConnectSitesAsync(user.Id, ["spj", "krw"], "u", "pw", default);
            output.WriteLine($"sign in on SPJ + KRW (down): {sw.Elapsed.TotalSeconds:0.0} s, KRW connects so far: {nas.Krw.Connects}");
            return r.ToDictionary(x => x.Server);
        }

        var first = await Connect();
        var again = await Connect();

        Assert.Equal("connected", first["spj"].Status);
        Assert.Equal("connected", again["spj"].Status);
        Assert.Equal((first["krw"].Status, first["krw"].Code, first["krw"].Error), (again["krw"].Status, again["krw"].Code, again["krw"].Error));
        Assert.Equal("unreachable", again["krw"].Status);
        Assert.Equal(1, nas.Krw.Connects);
    }

    /// The iPop API as the Files page sees it: SPJ (open) never answers its listing, the other sites are not checked yet.
    private sealed class SlowSiteApi : HttpMessageHandler
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Checked = new();
        public readonly TaskCompletionSource Listing = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            string? json = null;
            if (path == "/api/files/shares") { await Listing.Task.WaitAsync(ct); json = """["/ICT"]"""; }
            else if (path == "/api/files/credentials")
                json = "[" + string.Join(",", Sites.Select(s => $$"""{"server":"{{s}}","hasCredential":true,"isInvalid":false,"username":"u"}""")) + "]";
            else if (path == "/api/files/credential") json = """{"server":"spj","hasCredential":true,"isInvalid":false,"username":"u"}""";
            else if (path == "/api/files/status")
                json = "[" + string.Join(",", Sites.Select(s => $$"""{"server":"{{s}}","state":"unchecked","username":"u"}""")) + "]";
            else if (path == "/api/files/status/check")
            {
                var site = req.RequestUri.Query["?server=".Length..];
                Checked.Enqueue(site);
                json = $$"""{"server":"{{site}}","state":"connected","username":"u"}""";
            }
            return json is null ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        }

        private static readonly string[] Sites = ["spj", "krw", "jtb", "smg"];
    }

    /// The page only needs the layout to take its title: this one shows nothing and starts nothing.
    private sealed class QuietLayout : IPop.Web.Layout.MainLayout
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder) { }
    }

    /// Gives a component made by the test a place to render.
    private sealed class Slot : IComponent
    {
        public RenderHandle Handle { get; private set; }
        public void Attach(RenderHandle handle) => Handle = handle;
        public Task SetParametersAsync(ParameterView parameters) => Task.CompletedTask;
    }

    [Fact]
    public async Task Other_sites_are_checked_while_the_open_site_is_still_loading()
    {
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var api = new SlowSiteApi();
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        ctx.Services.AddScoped<OverlayStack>();
        ctx.Services.AddSingleton(new PhoneState(ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(http); ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(new IPop.Web.Services.MediaStream(auth, http));
        ctx.Services.AddSingleton(new FileState(auth)); ctx.Services.AddSingleton(new ToastService()); ctx.Services.AddSingleton(new ConfirmService());

        var layout = new QuietLayout();
        ((IComponent)layout).Attach(ctx.Render<Slot>().Instance.Handle);

        var cut = ctx.Render<IPop.Web.Pages.Files>(p => p.AddCascadingValue<IPop.Web.Layout.MainLayout>(layout));

        await cut.WaitForAssertionAsync(() => Assert.Equal(["jtb", "krw", "smg"], api.Checked.Order()), Guard);
        Assert.False(api.Listing.Task.IsCompleted);   // SPJ has still not answered

        api.Listing.SetResult();
        await cut.WaitForAssertionAsync(() => Assert.Equal(["jtb", "krw", "smg", "spj"], api.Checked.Order()), Guard);   // each site once
    }

    // ── A6: Ctrl+K while one NAS is down ──

    [Fact]
    public async Task After_one_search_the_next_ones_do_not_wait_for_a_nas_that_is_down()
    {
        // The clock never moves: a site that pauses, or is waited for, ends as "still searching" when the budget is over.
        using var h = new NasHarness(new SynologySessionCache(new FakeTimeProvider(), maxLoginJitter: TimeSpan.FromSeconds(2)));
        using var nas = new TwoSites();
        var me = await StoredUser(h, "99630", "spj", "krw");
        await using var sp = new ServiceCollection().AddScoped<IFileAccessService>(_ => nas.Svc(h)).BuildServiceProvider();
        var provider = new FilesSearchProvider(nas.Svc(h), budget: Guard, scopes: sp.GetRequiredService<IServiceScopeFactory>());
        async Task<string?> Search()
        {
            var sw = Stopwatch.StartNew();
            var page = await provider.SearchAsync(new SearchQuery(me, "report", 1, 20), default);
            output.WriteLine($"search: {sw.Elapsed.TotalSeconds:0.0} s, KRW connects so far: {nas.Krw.Connects}, message: {page.Message}");
            return page.Message;
        }

        var first = await Search();
        Assert.Equal(1, nas.Krw.Connects);
        var second = await Search();

        Assert.Contains("KRW did not answer.", first);
        Assert.Contains("KRW did not answer.", second);
        Assert.DoesNotContain("still searching", second);
        Assert.Equal(1, nas.Krw.Connects);   // answered from the mark, without a new 3 s connect
    }
}
