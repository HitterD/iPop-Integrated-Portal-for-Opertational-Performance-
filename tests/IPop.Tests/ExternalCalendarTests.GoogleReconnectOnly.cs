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
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// No new Google connections (owner, 29 Dec 2026), over a loopback host with the real endpoint maps: start and callback refuse anyone
/// without a Google account, a reconnect only ever updates that same account, and Disconnect ends it for good.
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

    private static async Task<(WebApplication App, HttpClient Client)> StartGoogleHostAsync(TestDb t, FakeGoogle google)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddMemoryCache();
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        b.Services.AddSingleton<IGoogleCalendarClient>(google);
        b.Services.AddSingleton<ICalDavClient>(new FakeCalDav());
        b.Services.AddSingleton(Secrets());
        b.Services.AddSingleton(new ExternalCalendarOptions { PublicWebUrl = "https://ipop.test" });
        b.Services.AddSingleton<IRealtime>(new NoRealtime());
        b.Services.AddScoped<ExternalCalendarSync>();
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, SubAuth>("test", _ => { });
        b.Services.AddAuthorization();
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapExternalCalendarAccounts();
        app.MapGoogleCalendarConnect();
        await app.StartAsync();
        // The binding cookie is Secure and the host is plain http, so the tests carry it by hand.
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(app.Urls.First()) };
        return (app, client);
    }

    private static Task<HttpResponseMessage> As(HttpClient c, User user, HttpMethod method, string path)
    {
        var r = new HttpRequestMessage(method, path);
        r.Headers.Add("X-Test-Sub", user.Id.ToString());
        return c.SendAsync(r);
    }

    private const string GoogleStart = "/api/calendar/connect/google/start";

    /// Starts a sign-in, returns how to come back from Google with its state and cookie.
    private static async Task<Func<Task<string>>> StartSignInAsync(HttpClient c, User user)
    {
        var res = await As(c, user, HttpMethod.Get, GoogleStart);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var state = (await res.Content.ReadAsStringAsync()).Split("state=")[1].Split('"')[0];
        var cookie = Assert.Single(res.Headers.GetValues("Set-Cookie")).Split(';')[0];
        return async () =>
        {
            var back = new HttpRequestMessage(HttpMethod.Get, $"/api/calendar/connect/google/callback?code=x&state={state}");
            back.Headers.Add("Cookie", cookie);
            var done = await c.SendAsync(back);
            Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
            return done.Headers.Location!.ToString();
        };
    }

    [Fact]
    public async Task Start_refuses_anyone_without_a_google_account_of_their_own()
    {
        using var t = new TestDb();
        var fresh = t.AddUser("100");
        var office = t.AddUser("200");
        var owner = t.AddUser("300");
        AddAccount(t, office.Id);
        AddAccount(t, owner.Id, ExternalCalendarProviders.Google);
        var (app, c) = await StartGoogleHostAsync(t, new FakeGoogle());
        await using var _ = app;

        foreach (var user in new[] { fresh, office })
        {
            var res = await As(c, user, HttpMethod.Get, GoogleStart);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.Contains("no_new_google", await res.Content.ReadAsStringAsync());
            Assert.False(res.Headers.Contains("Set-Cookie"));
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync(GoogleStart)).StatusCode);
    }

    [Fact]
    public async Task Owner_reconnects_the_same_google_account_and_keeps_the_row()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddAccount(t, me.Id, ExternalCalendarProviders.Google, defaultPrivate: false);
        a.IsInvalid = true; a.InvalidatedAt = DateTime.UtcNow;
        await t.Db.SaveChangesAsync();
        var (app, c) = await StartGoogleHostAsync(t, new FakeGoogle());
        await using var _ = app;

        var comeBack = await StartSignInAsync(c, me);
        Assert.Equal("https://ipop.test/calendar?settings=connected", await comeBack());

        var row = Assert.Single(await t.Verify().ExternalCalendarAccounts.ToListAsync());
        Assert.Equal(a.Id, row.Id);
        Assert.False(row.IsInvalid);
        Assert.False(row.DefaultPrivate);
        Assert.Equal("r", Secrets().Unprotect(row.ProtectedSecret));
    }

    [Fact]
    public async Task Reconnect_cannot_be_used_to_connect_another_google_account()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddAccount(t, me.Id, ExternalCalendarProviders.Google);
        var (app, c) = await StartGoogleHostAsync(t, new FakeGoogle { Account = "other@gmail.com" });
        await using var _ = app;

        var comeBack = await StartSignInAsync(c, me);
        Assert.Equal("https://ipop.test/calendar?settings=google-other-account", await comeBack());

        var row = Assert.Single(await t.Verify().ExternalCalendarAccounts.ToListAsync());
        Assert.Equal((a.Id, "me@gmail.com", a.ProtectedSecret), (row.Id, row.AccountEmail, row.ProtectedSecret));
    }

    [Fact]
    public async Task Disconnect_is_owner_only_and_ends_google_for_that_user_even_for_a_sign_in_already_started()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var other = t.AddUser("200");
        var a = AddAccount(t, me.Id, ExternalCalendarProviders.Google);
        await Sync(t, google: new FakeGoogle { Events = [new ICalEvent("e1", null, "Dentist", null, null, Today.AddDays(1), Today.AddDays(1).AddHours(1), false, false, false, false, false)] })
            .SyncAsync(a.Id, default);
        Assert.Single(await t.Verify().CalendarEvents.ToListAsync());
        var (app, c) = await StartGoogleHostAsync(t, new FakeGoogle());
        await using var _ = app;

        Assert.DoesNotContain("me@gmail.com", await (await As(c, other, HttpMethod.Get, "/api/calendar/external/accounts")).Content.ReadAsStringAsync());
        Assert.Contains("me@gmail.com", await (await As(c, me, HttpMethod.Get, "/api/calendar/external/accounts")).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await As(c, other, HttpMethod.Delete, $"/api/calendar/external/accounts/{a.Id}")).StatusCode);

        var comeBack = await StartSignInAsync(c, me);
        Assert.Equal(HttpStatusCode.NoContent, (await As(c, me, HttpMethod.Delete, $"/api/calendar/external/accounts/{a.Id}")).StatusCode);
        Assert.Equal("https://ipop.test/calendar?settings=google-other-account", await comeBack());
        Assert.Equal(HttpStatusCode.Forbidden, (await As(c, me, HttpMethod.Get, GoogleStart)).StatusCode);
        Assert.Empty(await t.Verify().ExternalCalendarAccounts.ToListAsync());
        Assert.Empty(await t.Verify().CalendarEvents.ToListAsync());
    }
}
