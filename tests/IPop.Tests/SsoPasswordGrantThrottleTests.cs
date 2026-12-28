using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using IPop.Api;
using IPop.Api.Endpoints;
using IPop.Api.Sso;
using IPop.Infrastructure.Auth;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace IPop.Tests;

/// BIGIS smoke 333 (main-fd18d6d1), step 3: wrong passwords sent by an app through the OIDC password grant were never
/// throttled — the 5th and 6th wrong ones still said "Wrong employee ID or password." and the right password straight
/// after got tokens. Since #142 those failures no longer count on the account, so /connect/token was open to unlimited
/// guessing. The unit tests of #142 passed because they handed AuthWorkflow their own ClientLoginAttempts; production
/// used the static ClientLoginAttempts.Shared, built before its own Window field was set (a zero window: every failure
/// expired at once). These tests go through the real pipeline instead: OpenIddict, the registered clients from
/// Oidc:Clients, SsoEndpoints, and the production service registration (AuthServices.AddIPopAuth) — nothing injected
/// into the throttle except the clock.
public sealed class SsoPasswordGrantThrottleTests : IAsyncLifetime
{
    private const string Nik = "20140312";
    private const string Password = "Correct-Horse-9";
    private const string AppMessage = "Too many wrong passwords from this app";

    private readonly TestDb t = new();
    private readonly FakeTimeProvider clock = new(DateTimeOffset.UtcNow);
    private WebApplication app = null!;
    private HttpClient http = null!;

    public async Task InitializeAsync()
    {
        var u = t.AddUser(Nik, passwordHash: new Argon2PasswordHasher().Hash(Password), mustChange: false);
        t.AddUser("20140313", passwordHash: new Argon2PasswordHasher().Hash(Password), mustChange: false);

        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Key"] = new string('k', 64),
            ["Oidc:Enabled"] = "true",
            ["Oidc:AllowHttp"] = "true",
            ["Oidc:Clients:0:ClientId"] = "idesk", ["Oidc:Clients:0:ClientSecret"] = "idesk-secret",
            ["Oidc:Clients:0:RedirectUris:0"] = "http://127.0.0.1:6399/callback", ["Oidc:Clients:0:AllowPassword"] = "true",
            ["Oidc:Clients:1:ClientId"] = "other-app", ["Oidc:Clients:1:ClientSecret"] = "other-secret",
            ["Oidc:Clients:1:RedirectUris:0"] = "http://127.0.0.1:6398/callback", ["Oidc:Clients:1:AllowPassword"] = "true",
        });
        var s = b.Services;
        s.AddScoped(_ => new IPopDbContext(t.Options));
        s.AddDataProtection().UseEphemeralDataProtectionProvider();
        s.AddIPopCoreServices();
        s.AddIPopAuth(b.Configuration);                         // production registration, as in Program
        s.AddScoped(typeof(IPop.Application.Auth.IPasswordReset), _ => RemoteAuthHost.Noop.For(typeof(IPop.Application.Auth.IPasswordReset)));
        s.AddIPopSso(b.Configuration);
        s.AddSingleton<TimeProvider>(clock);                     // the only test seam: the clock
        s.AddAuthentication();
        s.AddAuthorization();
        s.AddRateLimiter(o => o.AddPolicy("auth-reset", _ => System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("all")));
        app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapAuth();
        app.MapSso("http://127.0.0.1:1");
        await SsoSetup.SeedClientsAsync(app.Services, app.Configuration, CancellationToken.None);
        await app.StartAsync();
        http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        http.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
        t.Dispose();
    }

    private async Task<(HttpStatusCode Status, string? Error, string? Description, bool Token)> Grant(string password,
        string client = "idesk", string nik = Nik)
    {
        var res = await http.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password", ["username"] = nik, ["password"] = password, ["scope"] = "openid profile",
            ["client_id"] = client, ["client_secret"] = client == "idesk" ? "idesk-secret" : "other-secret",
        }));
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var r = doc.RootElement;
        string? Str(string n) => r.TryGetProperty(n, out var v) ? v.GetString() : null;
        return (res.StatusCode, Str("error"), Str("error_description"), r.TryGetProperty("access_token", out _));
    }

    private async Task<HttpStatusCode> WebLogin(string password, string nik = Nik)
        => (await http.PostAsJsonAsync("/api/auth/login", new { nik, password, deviceFingerprint = "browser-test" })).StatusCode;

    [Fact]
    public async Task Five_wrong_passwords_from_an_app_block_that_app_even_with_the_right_password_for_the_window()
    {
        var ok = await Grant(Password);
        Assert.True(ok.Token, $"baseline grant failed: {ok.Error} {ok.Description}");

        for (var i = 1; i <= 4; i++)
        {
            var r = await Grant("wrong-" + i);
            Assert.Equal(("invalid_grant", "Wrong employee ID or password."), (r.Error, r.Description));
        }
        for (var i = 5; i <= 6; i++)
        {
            var r = await Grant("wrong-" + i);
            Assert.Equal(HttpStatusCode.BadRequest, r.Status);
            Assert.Equal("invalid_grant", r.Error);
            Assert.StartsWith(AppMessage, r.Description);
        }

        var right = await Grant(Password);
        Assert.False(right.Token);
        Assert.Equal("invalid_grant", right.Error);
        Assert.StartsWith(AppMessage, right.Description);

        clock.Advance(TimeSpan.FromMinutes(14));
        Assert.StartsWith(AppMessage, (await Grant(Password)).Description);

        // The account itself is untouched: no counter, no lock.
        var u = await t.Verify().Users.SingleAsync(x => x.Nik == Nik);
        Assert.Equal(0, u.FailedLoginCount);
        Assert.Null(u.LockedUntil);

        clock.Advance(TimeSpan.FromMinutes(2));                  // 16 minutes after the first failure
        Assert.True((await Grant(Password)).Token);
    }

    [Fact]
    public async Task The_block_is_per_app_and_per_account_the_web_login_and_other_apps_still_work()
    {
        for (var i = 1; i <= 5; i++) await Grant("wrong-" + i);
        Assert.StartsWith(AppMessage, (await Grant(Password)).Description);

        Assert.True((await Grant(Password, client: "other-app")).Token);
        Assert.True((await Grant(Password, nik: "20140313")).Token);
        Assert.Equal(HttpStatusCode.OK, await WebLogin(Password));
    }

    [Fact]
    public async Task Unknown_employee_ids_are_throttled_the_same_way_so_the_answer_does_not_reveal_who_exists()
    {
        for (var i = 1; i <= 4; i++)
            Assert.Equal("Wrong employee ID or password.", (await Grant("wrong", nik: "99999999")).Description);
        Assert.StartsWith(AppMessage, (await Grant("wrong", nik: "99999999")).Description);
    }

    [Fact]
    public async Task A_locked_account_still_refuses_the_app_with_the_right_password()
    {
        await t.Verify().Users.Where(x => x.Nik == Nik)
            .ExecuteUpdateAsync(x => x.SetProperty(u => u.LockedUntil, DateTime.UtcNow.AddMinutes(10)));

        var r = await Grant(Password);
        Assert.False(r.Token);
        Assert.Equal("invalid_grant", r.Error);
        Assert.Equal("This account is locked. Try again later, or use Sign in with iPop.", r.Description);
    }

    [Fact]
    public async Task A_right_password_from_the_app_clears_its_count()
    {
        for (var i = 1; i <= 4; i++) await Grant("wrong-" + i);
        Assert.True((await Grant(Password)).Token);
        for (var i = 1; i <= 4; i++)
            Assert.Equal("Wrong employee ID or password.", (await Grant("wrong-again-" + i)).Description);
    }

    [Fact]
    public void Production_shared_attempts_has_the_15_minute_window()
    {
        // The root cause in one line: the static instance must see Window, not default(TimeSpan).
        var shared = ClientLoginAttempts.Shared;
        var key = "probe-" + Guid.NewGuid();
        for (var i = 0; i < ClientLoginAttempts.MaxFailures; i++) shared.RecordFailure(key, "x");
        Assert.True(shared.IsBlocked(key, "x"));
        shared.RecordSuccess(key, "x");
    }
}
