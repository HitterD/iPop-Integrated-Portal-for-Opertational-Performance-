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
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Item 230 step C: presenceChanged(nik, ..) goes only to connections that have not opted out with PresenceIdOnly
/// (and always to admins); presenceChangedById reaches everyone. Real /hubs/app on a loopback port, real websockets.
public sealed class RealtimePresenceOptOutTests : IAsyncLifetime
{
    private WebApplication app = null!;
    private string url = "";
    private readonly List<HubConnection> hubs = [];

    public async Task InitializeAsync()
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddSignalR();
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
        await app.StopAsync();
        await app.DisposeAsync();
    }

    private sealed record Client(HubConnection Hub, ConcurrentQueue<string> Legacy, ConcurrentQueue<Guid> ById);

    private async Task<Client> ConnectAsync(string nik, bool admin = false)
    {
        var hub = new HubConnectionBuilder()
            .WithUrl($"{url}/hubs/app", o =>
            {
                o.Headers["X-Test-Nik"] = nik;
                if (admin) o.Headers["X-Test-Admin"] = "1";
            })
            .Build();
        var c = new Client(hub, new(), new());
        hub.On<string, string>(RealtimeEvents.PresenceChanged, (n, _) => c.Legacy.Enqueue(n));
        hub.On<Guid, string>(RealtimeEvents.PresenceChangedById, (id, _) => c.ById.Enqueue(id));
        await hub.StartAsync();
        hubs.Add(hub);
        return c;
    }

    /// Broadcasts and waits until every client saw the id event (which goes to all), so a missing legacy event
    /// really means "not sent" rather than "not arrived yet".
    private async Task BroadcastAsync(Guid id, params Client[] all)
    {
        await app.Services.GetRequiredService<PresenceBroadcaster>().BroadcastAsync("90001", id, "on");
        var until = DateTime.UtcNow.AddSeconds(10);
        while (all.Any(c => !c.ById.Contains(id)) && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.All(all, c => Assert.Contains(id, c.ById));
        await Task.Delay(100); // both events are sent back to back on the same connection; give the second one room
    }

    [Fact]
    public async Task Id_only_connection_gets_no_legacy_event_while_a_plain_one_still_does()
    {
        var idOnly = await ConnectAsync("90002");
        var plain = await ConnectAsync("90003");
        await PresenceClient.OptOutAsync(idOnly.Hub, idOnly: true);

        await BroadcastAsync(Guid.NewGuid(), idOnly, plain);

        Assert.Empty(idOnly.Legacy);
        Assert.Equal(["90001"], plain.Legacy);
    }

    [Fact]
    public async Task Admin_keeps_the_legacy_event_after_opting_out()
    {
        var admin = await ConnectAsync("90004", admin: true);
        Assert.False(await admin.Hub.InvokeAsync<bool>(RealtimeEvents.PresenceIdOnlyMethod));

        await BroadcastAsync(Guid.NewGuid(), admin);

        Assert.Equal(["90001"], admin.Legacy);
    }

    [Fact]
    public async Task Client_flag_off_sends_nothing_and_the_tab_keeps_the_legacy_event()
    {
        Assert.False(PresenceClient.IdOnly);
        var tab = await ConnectAsync("90005");
        await PresenceClient.OptOutAsync(tab.Hub); // the shipped flag (false): no hub call

        await BroadcastAsync(Guid.NewGuid(), tab);

        Assert.Equal(["90001"], tab.Legacy);
    }

    [Fact]
    public async Task Reconnect_is_a_new_connection_back_in_the_legacy_group_until_it_opts_out_again()
    {
        var tab = await ConnectAsync("90006");
        Assert.True(await tab.Hub.InvokeAsync<bool>(RealtimeEvents.PresenceIdOnlyMethod));
        await BroadcastAsync(Guid.NewGuid(), tab);
        Assert.Empty(tab.Legacy);

        await tab.Hub.StopAsync();
        await tab.Hub.StartAsync();
        await BroadcastAsync(Guid.NewGuid(), tab);
        Assert.Equal(["90001"], tab.Legacy);

        await PresenceClient.OptOutAsync(tab.Hub, idOnly: true);
        tab.Legacy.Clear();
        await BroadcastAsync(Guid.NewGuid(), tab);
        Assert.Empty(tab.Legacy);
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
