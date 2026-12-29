using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using IPop.Api.Endpoints;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar.External;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Google Calendar is closed (owner, 29 Dec 2026), over a loopback host with the app's real connected-calendar wiring: nobody can start
/// or finish a Google sign-in, and an account stored earlier stays untouched until its owner disconnects it.
public partial class ExternalCalendarTests
{
    private sealed class NoRealtime : IRealtime
    {
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class SubAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Sub", out var sub)) return Task.FromResult(AuthenticateResult.NoResult());
            var id = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, sub.ToString())], "test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(id), "test")));
        }
    }

    private static async Task<(WebApplication App, HttpClient Client)> StartHostAsync(TestDb t)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        b.Services.AddSingleton(Dp);
        b.Services.AddExternalCalendar(b.Configuration, outboundWorkers: false);
        b.Services.AddSingleton<IGoogleCalendarClient>(new FakeGoogle());   // configured, and never the real Google
        b.Services.AddSingleton<ICalDavClient>(new FakeCalDav());
        b.Services.AddSingleton<IRealtime>(new NoRealtime());
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, SubAuth>("test", _ => { });
        b.Services.AddAuthorization();
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapExternalCalendar();
        await app.StartAsync();
        return (app, new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static Task<HttpResponseMessage> As(HttpClient c, User user, HttpMethod method, string path)
    {
        var r = new HttpRequestMessage(method, path);
        r.Headers.Add("X-Test-Sub", user.Id.ToString());
        return c.SendAsync(r);
    }

    [Fact]
    public async Task Google_start_and_callback_are_refused_for_everyone_and_change_nothing()
    {
        using var t = new TestDb();
        var fresh = t.AddUser("100");
        var owner = t.AddUser("200");
        var a = AddAccount(t, owner.Id, ExternalCalendarProviders.Google);
        a.IsInvalid = true; a.InvalidatedAt = DateTime.UtcNow;
        await t.Db.SaveChangesAsync();
        var (app, c) = await StartHostAsync(t);
        await using var _ = app;

        foreach (var user in new[] { fresh, owner })
        {
            foreach (var path in new[] { "/api/calendar/connect/google/start", "/api/calendar/connect/google/callback?code=x&state=y" })
            {
                var res = await As(c, user, HttpMethod.Get, path);
                Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
                Assert.False(res.Headers.Contains("Set-Cookie"));
            }
        }
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/api/calendar/connect/google/callback?code=x&state=y")).StatusCode);

        var row = Assert.Single(await t.Verify().ExternalCalendarAccounts.ToListAsync());
        Assert.Equal((a.Id, true, a.ProtectedSecret), (row.Id, row.IsInvalid, row.ProtectedSecret));
    }

    [Fact]
    public async Task A_stopped_google_account_is_listed_to_its_owner_only_and_only_the_owner_removes_it()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var other = t.AddUser("200");
        var a = AddAccount(t, me.Id, ExternalCalendarProviders.Google);
        a.IsInvalid = true; a.InvalidatedAt = DateTime.UtcNow;
        await t.Db.SaveChangesAsync();
        var (app, c) = await StartHostAsync(t);
        await using var _ = app;
        const string accounts = "/api/calendar/external/accounts";

        Assert.Contains("me@gmail.com", await (await As(c, me, HttpMethod.Get, accounts)).Content.ReadAsStringAsync());
        Assert.DoesNotContain("me@gmail.com", await (await As(c, other, HttpMethod.Get, accounts)).Content.ReadAsStringAsync());

        var sync = await As(c, me, HttpMethod.Post, $"{accounts}/{a.Id}/sync");
        Assert.Equal(HttpStatusCode.Conflict, sync.StatusCode);
        Assert.DoesNotContain("Reconnect", await sync.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.NotFound, (await As(c, other, HttpMethod.Delete, $"{accounts}/{a.Id}")).StatusCode);
        Assert.Single(await t.Verify().ExternalCalendarAccounts.ToListAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await As(c, me, HttpMethod.Delete, $"{accounts}/{a.Id}")).StatusCode);
        Assert.Empty(await t.Verify().ExternalCalendarAccounts.ToListAsync());
    }
}
