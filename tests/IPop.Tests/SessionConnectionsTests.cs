using System.Security.Claims;
using System.Text.Encodings.Web;
using IPop.Api.Realtime;
using IPop.Infrastructure.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Audit S7: a hub connection opened before the lock / revoke is closed, over real websockets.
public class SessionConnectionsTests
{
    [Authorize] private sealed class AnyHub : Hub;

    [Authorize] private sealed class FailingHub : Hub
    {
        public override Task OnConnectedAsync() => throw new InvalidOperationException("database down");
    }

    private sealed class HeaderAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", Request.Headers["X-User"].ToString()), new Claim(AccessTokenGuard.SessionClaim, Request.Headers["X-Family"].ToString())], "test")), "test")));
    }

    /// Without the clean-up such a connection stayed in the list until the server restarted.
    [Fact]
    public async Task A_hub_that_fails_while_connecting_leaves_nothing_behind()
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddSingleton<SessionConnections>();
        b.Services.AddSignalR(o => o.AddFilter<SessionConnections>());
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, HeaderAuth>("test", _ => { });
        b.Services.AddAuthorization();
        await using var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapHub<FailingHub>("/hub");
        await app.StartAsync();
        await using var hub = new HubConnectionBuilder().WithUrl(app.Urls.First() + "/hub", o => { o.Headers["X-User"] = Guid.NewGuid().ToString(); o.Headers["X-Family"] = Guid.NewGuid().ToString(); }).Build();
        var closed = new TaskCompletionSource();
        hub.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
        await hub.StartAsync();                                                  // the handshake succeeds, then the hub throws
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, app.Services.GetRequiredService<SessionConnections>().Count);
        await app.StopAsync();
    }

    [Fact]
    public async Task Only_connections_whose_sign_in_is_over_are_closed()
    {
        using var t = new TestDb();
        var (ok, locked, typo, gone) = (t.AddUser("OK"), t.AddUser("LOCKED"), t.AddUser("TYPO"), t.AddUser("GONE"));
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddSingleton<SessionConnections>();
        b.Services.AddSignalR(o => o.AddFilter<SessionConnections>());
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, HeaderAuth>("test", _ => { });
        b.Services.AddAuthorization();
        await using var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapHub<AnyHub>("/hub");
        await app.StartAsync();

        var hubs = new List<HubConnection>();
        async Task<Task> Connect(Guid user, Guid family)
        {
            var hub = new HubConnectionBuilder().WithUrl(app.Urls.First() + "/hub", o => { o.Headers["X-User"] = user.ToString(); o.Headers["X-Family"] = family.ToString(); }).Build();
            var closed = new TaskCompletionSource();
            hub.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
            await hub.StartAsync();
            hubs.Add(hub);
            return closed.Task;
        }
        var (keep, revoked) = (t.SignIn(ok.Id), t.SignIn(ok.Id));
        var stays = await Connect(ok.Id, keep);
        var stays2 = await Connect(typo.Id, t.SignIn(typo.Id));
        Task[] end = [await Connect(ok.Id, revoked), await Connect(locked.Id, t.SignIn(locked.Id)), await Connect(gone.Id, t.SignIn(gone.Id))];
        var connections = app.Services.GetRequiredService<SessionConnections>();
        var now = DateTime.UtcNow;
        for (var i = 0; i < 100 && connections.Count < 5; i++) await Task.Delay(20);   // the server registers just after the client's handshake
        Assert.Equal(0, await connections.CloseEndedAsync(t.Verify(), now, default));

        using (var db = t.Verify())
        {
            db.AuthSessions.Single(s => s.FamilyId == revoked).RevokedAt = now;
            db.Users.Single(u => u.Id == locked.Id).LockedUntil = new DateTime(9999, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            db.Users.Single(u => u.Id == typo.Id).LockedUntil = now.AddMinutes(15);
            db.Users.Single(u => u.Id == gone.Id).IsActive = false;
            db.SaveChanges();
        }
        Assert.Equal(3, await connections.CloseEndedAsync(t.Verify(), now, default));
        await Task.WhenAll(end).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(stays.IsCompleted || stays2.IsCompleted);
        for (var i = 0; i < 100 && connections.Count > 2; i++) await Task.Delay(20);
        Assert.Equal(2, connections.Count);
        foreach (var h in hubs) await h.DisposeAsync();
        await app.StopAsync();
    }
}
