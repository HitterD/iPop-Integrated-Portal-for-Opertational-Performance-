using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Encodings.Web;
using IPop.Api.Presence;
using IPop.Api.Realtime;
using IPop.Application.Realtime;
using IPop.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Item 261 (NIK step D, after item 230 step C): presenceChanged(nik, ..) goes to admins only by default; a non-admin
/// connection joins the legacy group only under a server switch (Presence:ClientIdOnly=false rollback, or
/// Presence:LegacyForUnmarkedClients=true for unmarked old tabs). presenceChangedById reaches everyone.
/// Real /hubs/app on a loopback port, real websockets.
public sealed class RealtimePresenceOptOutTests : IAsyncLifetime
{
    private WebApplication? app;
    private string url = "";
    private readonly List<HubConnection> hubs = [];
    private readonly ConnectedSignal connected = new();
    private const string Marker = "testMarker";

    public Task InitializeAsync() => Task.CompletedTask;

    private async Task StartAsync(bool? clientIdOnly = null, bool? legacyForUnmarked = null)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        if (clientIdOnly is { } c) b.Configuration[PresenceLegacyPolicy.ClientIdOnlyKey] = c.ToString();
        if (legacyForUnmarked is { } l) b.Configuration[PresenceLegacyPolicy.LegacyForUnmarkedKey] = l.ToString();
        b.Services.AddSignalR(o => o.AddFilter(connected));
        b.Services.AddSingleton<IRealtime, HubRealtime>();
        b.Services.AddSingleton<PresenceBroadcaster>();
        b.Services.AddSingleton<PresenceConnections>();
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, HeaderAuth>("test", _ => { });
        b.Services.AddAuthorization();
        app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapHub<AppHub>("/hubs/app").RequireAuthorization();
        await app.StartAsync();
        url = app.Urls.First();
    }

    public async Task DisposeAsync()
    {
        foreach (var h in hubs) await h.DisposeAsync();
        if (app is not null) { await app.StopAsync(); await app.DisposeAsync(); }
    }

    private sealed record Client(HubConnection Hub, ConcurrentQueue<string> Legacy, ConcurrentQueue<Guid> ById,
        ConcurrentDictionary<Guid, TaskCompletionSource> Markers);

    /// marked = the shipped Web client: /hubs/app?idOnly=1 (PresenceClient.HubUrl).
    private async Task<Client> ConnectAsync(string nik, bool admin = false, bool marked = false)
    {
        var hubUrl = PresenceClient.HubUrl(new Uri($"{url}/hubs/app"), idOnly: marked);
        var hub = new HubConnectionBuilder()
            .WithUrl(hubUrl, o =>
            {
                o.Headers["X-Test-Nik"] = nik;
                if (admin) o.Headers["X-Test-Admin"] = "1";
            })
            .Build();
        var c = new Client(hub, new(), new(), new());
        hub.On<string, string>(RealtimeEvents.PresenceChanged, (n, _) => c.Legacy.Enqueue(n));
        hub.On<Guid, string>(RealtimeEvents.PresenceChangedById, (id, _) => c.ById.Enqueue(id));
        hub.On<Guid>(Marker, id => Signal(c.Markers, id).TrySetResult());
        hubs.Add(hub);
        await StartHubAsync(hub);
        return c;
    }

    /// The client's StartAsync returns on the handshake answer, before the server has registered the connection and
    /// run AppHub.OnConnectedAsync (group joins). A broadcast in that gap skips the connection, so wait for the server.
    private async Task StartHubAsync(HubConnection hub)
    {
        await hub.StartAsync();
        await Signal(connected.Done, hub.ConnectionId!).Task;
    }

    private static TaskCompletionSource Signal<TKey>(ConcurrentDictionary<TKey, TaskCompletionSource> all, TKey key)
        where TKey : notnull => all.GetOrAdd(key, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    /// Broadcasts, then sends a marker to everyone and waits for it. A connection delivers in order, so once the marker
    /// is there both presence events were handled: a missing legacy event means "not sent", not "not arrived yet".
    private async Task BroadcastAsync(Guid id, params Client[] all)
    {
        await app!.Services.GetRequiredService<PresenceBroadcaster>().BroadcastAsync("90001", id, "on");
        await app.Services.GetRequiredService<IRealtime>().ToAllAsync(Marker, id);
        await Task.WhenAll(all.Select(c => Signal(c.Markers, id).Task)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(all, c => Assert.Contains(id, c.ById));
    }

    [Fact]
    public async Task Marked_connection_never_gets_the_legacy_event_even_without_calling_PresenceIdOnly()
    {
        await StartAsync();
        var tab = await ConnectAsync("90002", marked: true);

        await BroadcastAsync(Guid.NewGuid(), tab); // right after connect: no one-RTT window

        Assert.Empty(tab.Legacy);
    }

    [Fact]
    public async Task Unmarked_non_admin_gets_no_legacy_event_by_default()
    {
        await StartAsync();
        var oldTab = await ConnectAsync("90003");

        await BroadcastAsync(Guid.NewGuid(), oldTab);

        Assert.Empty(oldTab.Legacy);
    }

    [Fact]
    public async Task Admin_gets_the_legacy_event_marked_or_not_and_cannot_opt_out()
    {
        await StartAsync();
        var admin = await ConnectAsync("90004", admin: true);
        var markedAdmin = await ConnectAsync("90014", admin: true, marked: true);
        Assert.False(await markedAdmin.Hub.InvokeAsync<bool>(RealtimeEvents.PresenceIdOnlyMethod));

        await BroadcastAsync(Guid.NewGuid(), admin, markedAdmin);

        Assert.Equal(["90001"], admin.Legacy);
        Assert.Equal(["90001"], markedAdmin.Legacy);
    }

    [Fact]
    public async Task Transition_switch_gives_unmarked_tabs_the_legacy_event_until_they_opt_out()
    {
        await StartAsync(legacyForUnmarked: true);
        var oldTab = await ConnectAsync("90005");
        var newTab = await ConnectAsync("90006", marked: true);

        await BroadcastAsync(Guid.NewGuid(), oldTab, newTab);
        Assert.Equal(["90001"], oldTab.Legacy);
        Assert.Empty(newTab.Legacy);

        await PresenceClient.OptOutAsync(oldTab.Hub, idOnly: true); // a step C build that opted out by hub call
        oldTab.Legacy.Clear();
        await BroadcastAsync(Guid.NewGuid(), oldTab);
        Assert.Empty(oldTab.Legacy);
    }

    [Fact]
    public async Task Rollback_switch_puts_every_connection_back_in_the_legacy_group_and_ignores_the_opt_out()
    {
        await StartAsync(clientIdOnly: false);
        var tab = await ConnectAsync("90007", marked: true);
        Assert.False(await tab.Hub.InvokeAsync<bool>(RealtimeEvents.PresenceIdOnlyMethod));

        await BroadcastAsync(Guid.NewGuid(), tab);

        Assert.Equal(["90001"], tab.Legacy);
    }

    [Fact]
    public async Task Reconnect_of_a_marked_tab_stays_id_only()
    {
        await StartAsync(legacyForUnmarked: true);
        var tab = await ConnectAsync("90008", marked: true);
        await tab.Hub.StopAsync();
        await StartHubAsync(tab.Hub); // same URL, so the marker rides along again

        await BroadcastAsync(Guid.NewGuid(), tab);

        Assert.Empty(tab.Legacy);
    }

    [Fact]
    public void Client_defaults_to_id_only_and_marks_the_hub_url()
    {
        Assert.True(PresenceClient.DefaultIdOnly);
        Assert.Equal("http://x/hubs/app?idOnly=1", PresenceClient.HubUrl(new Uri("http://x/hubs/app"), true).ToString());
        Assert.Equal("http://x/hubs/app", PresenceClient.HubUrl(new Uri("http://x/hubs/app"), false).ToString());
    }

    [Theory]
    [InlineData(null, null, false, false, false)]  // default: unmarked non-admin out
    [InlineData(null, null, true, false, false)]   // default: marked non-admin out
    [InlineData(null, null, false, true, true)]    // admin always in
    [InlineData(null, true, false, false, true)]   // transition: unmarked in
    [InlineData(null, true, true, false, false)]   // transition: marked still out
    [InlineData(false, null, true, false, true)]   // rollback: everyone in
    public void Policy_decides_the_legacy_group(bool? clientIdOnly, bool? legacy, bool marked, bool admin, bool join)
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [PresenceLegacyPolicy.ClientIdOnlyKey] = clientIdOnly?.ToString(),
            [PresenceLegacyPolicy.LegacyForUnmarkedKey] = legacy?.ToString(),
        }).Build();
        Assert.Equal(join, PresenceLegacyPolicy.OnConnect(cfg, admin, marked).Join);
    }

    [Fact]
    public void Web_presence_consumers_read_the_id_event_only()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "IPop.Web");
        var offenders = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".cs") || f.EndsWith(".razor")) && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(f => File.ReadAllText(f).Contains(".PresenceChanged +=")).ToList();
        Assert.Empty(offenders);
    }

    /// Completes per connection id once the server is done connecting it (registered, OnConnectedAsync returned).
    private sealed class ConnectedSignal : IHubFilter
    {
        public ConcurrentDictionary<string, TaskCompletionSource> Done { get; } = new();

        public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
        {
            var done = Signal(Done, context.Context.ConnectionId);
            try { await next(context); done.TrySetResult(); }
            catch (Exception ex) { done.TrySetException(ex); throw; }
        }
    }

    private sealed class HeaderAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Nik", out var nik)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new("nik", nik.ToString()) };
            if (Request.Headers.ContainsKey("X-Test-Admin")) claims.Add(new Claim(ClaimTypes.Role, "Admin"));
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), "test")));
        }
    }
}
