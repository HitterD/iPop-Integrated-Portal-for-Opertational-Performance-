using System.Security.Claims;
using System.Text.Encodings.Web;
using IPop.Api.Calls;
using IPop.Application.Calls;
using IPop.Application.Rbac;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// The Notifier stays on /hubs/calls all day (?client=notifier) for meeting rings. Closing the last browser tab must still
/// start the grace that ends a call. Real hub, real SignalR clients.
public sealed class CallHubNotifierTests
{
    [Theory]
    [InlineData("?client=notifier", true)]
    [InlineData("?client=NOTIFIER", true)]
    [InlineData("", false)]          // a second tab keeps the call
    public async Task Closing_the_browser_ends_the_call_although_the_notifier_stays_connected(string second, bool ends)
    {
        using var t = new TestDb();
        var user = t.AddUser("N1");
        var ended = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connections = new CallConnections(TimeSpan.FromMilliseconds(200), id => { ended.TrySetResult(id); return Task.CompletedTask; });
        await using var app = await StartAsync(t, connections);
        await using var other = Connect(app, second);
        await using var tab = Connect(app, "");
        await other.StartAsync();
        if (ends) Assert.False(connections.IsConnected(user.Id));     // it never counts as a place to take a call
        await tab.StartAsync();
        await WaitAsync(() => connections.IsConnected(user.Id));

        await tab.StopAsync();

        if (ends) Assert.Equal(user.Id, await ended.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        else
        {
            await Task.Delay(1000);
            Assert.False(ended.Task.IsCompleted);
        }
    }

    [Fact]
    public async Task The_notifier_going_away_does_not_touch_a_call_in_the_browser_and_it_still_gets_the_events()
    {
        using var t = new TestDb();
        var user = t.AddUser("N1");
        var ended = 0;
        var connections = new CallConnections(TimeSpan.FromMilliseconds(100), _ => { ended++; return Task.CompletedTask; });
        await using var app = await StartAsync(t, connections);
        await using var notifier = Connect(app, "?client=notifier");
        await using var tab = Connect(app, "");
        var got = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        notifier.On<string>("meetingRing", x => got.TrySetResult(x));
        await tab.StartAsync();
        await notifier.StartAsync();
        await WaitAsync(() => connections.IsConnected(user.Id));
        var hub = app.Services.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<CallHub>>();
        for (var i = 0; i < 50 && !got.Task.IsCompleted; i++)      // the group is joined a moment after the connection opens
        {
            await hub.Clients.Group($"user:{user.Id}").SendCoreAsync("meetingRing", ["hello"]);
            await Task.WhenAny(got.Task, Task.Delay(100));
        }
        Assert.True(got.Task.IsCompleted);

        await notifier.StopAsync();
        await Task.Delay(800);
        Assert.True(connections.IsConnected(user.Id));
        Assert.Equal(0, ended);
    }

    private static async Task WaitAsync(Func<bool> ready)
    {
        for (var i = 0; i < 100 && !ready(); i++) await Task.Delay(50);
        Assert.True(ready());
    }

    private static HubConnection Connect(WebApplication app, string query) =>
        new HubConnectionBuilder().WithUrl(app.Urls.First() + "/hubs/calls" + query, o => o.Headers.Add("X-Test-Nik", "N1")).Build();

    private static async Task<WebApplication> StartAsync(TestDb t, CallConnections connections)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddSignalR();
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        b.Services.AddScoped<ICallService>(sp => new IPop.Infrastructure.Calls.CallService(sp.GetRequiredService<IPopDbContext>()));
        b.Services.AddSingleton<IPermissionEvaluator, Allow>();
        b.Services.AddSingleton(connections);
        b.Services.AddSingleton<PushQueue>();
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization();
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapHub<CallHub>("/hubs/calls").RequireAuthorization();
        await app.StartAsync();
        return app;
    }

    private sealed class Allow : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(Request.Headers.TryGetValue("X-Test-Nik", out var nik)
            ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim("nik", nik!)], "test")), "test"))
            : AuthenticateResult.NoResult());
    }
}
