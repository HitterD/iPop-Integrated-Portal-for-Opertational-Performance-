using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using IPop.Api.Endpoints;
using IPop.Application.Auth;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Auth;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Admin > Sessions. "This device" comes from the access token's session family (sfam); a refresh token never
/// belongs in a URL, because every proxy in front of the API logs URLs (item 396).
public class AdminSessionTests
{
    private const string Headless = "HeadlessChrome|Windows|desktop|en-US|1440x900";
    private const string Desktop = "Google Chrome|Windows|desktop|en-US|1920x1080";

    private static readonly JwtTokenService Tokens = new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Key"] = new string('k', 64) }).Build());

    private sealed record Row(Guid Id, string Nik, bool IsCurrent);

    private static AuthSession Add(TestDb t, User u, Guid? family, string fingerprint = Desktop, string? refresh = null)
    {
        var s = new AuthSession
        {
            Id = Guid.NewGuid(), UserId = u.Id, FamilyId = family, DeviceFingerprint = fingerprint,
            RefreshTokenHash = Tokens.HashRefreshToken(refresh ?? Tokens.CreateRefreshToken()),
            CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(7),
        };
        t.Db.AuthSessions.Add(s);
        t.Db.SaveChanges();
        return s;
    }

    private static string Jwt(User u, Guid? family) => Tokens.CreateAccessToken(u.Id, u.Nik, ["Admin"], out _, family);

    private static async Task<bool> Alive(TestDb t, AuthSession s)
    {
        await using var v = t.Verify();
        return (await v.AuthSessions.SingleAsync(x => x.Id == s.Id)).RevokedAt is null;
    }

    [Theory]
    [InlineData("/api/admin/users/sessions")]
    [InlineData("/api/admin/users/20140312/sessions")]
    public async Task Lists_mark_only_the_callers_own_session_family(string url)
    {
        using var t = new TestDb();
        var admin = t.AddUser("20140312");
        var mine = Add(t, admin, Guid.NewGuid());
        Add(t, admin, Guid.NewGuid());
        Add(t, admin, null);
        await using var host = await Host.StartAsync(t);

        var rows = await host.Get(url, Jwt(admin, mine.FamilyId));

        Assert.Equal(3, rows.Count);
        Assert.Equal(mine.Id, Assert.Single(rows, r => r.IsCurrent).Id);
    }

    [Theory]
    [InlineData("/api/admin/users/sessions")]
    [InlineData("/api/admin/users/20140312/sessions")]
    public async Task A_refresh_token_in_the_query_is_ignored(string url)
    {
        using var t = new TestDb();
        var admin = t.AddUser("20140312");
        var mine = Add(t, admin, Guid.NewGuid());
        Add(t, admin, Guid.NewGuid(), refresh: "another-session");
        await using var host = await Host.StartAsync(t);

        var rows = await host.Get(url + "?refreshToken=another-session", Jwt(admin, mine.FamilyId));

        Assert.Equal(mine.Id, Assert.Single(rows, r => r.IsCurrent).Id);
    }

    [Fact]
    public async Task The_session_stays_current_after_a_refresh_rotates_it()
    {
        using var t = new TestDb();
        var admin = t.AddUser("20140312", mustChange: false);
        await t.Db.SaveChangesAsync();
        AuthWorkflow Wf() => new(t.Verify(), new Argon2PasswordHasher(), Tokens);
        var login = (await Wf().LoginAsync(new LoginRequest("20140312", "1234", "test-device"), null, default)).Item1!;
        var rotated = (await Wf().RefreshAsync(new RefreshRequest(login.RefreshToken), null, default)).Item1!;
        await using var host = await Host.StartAsync(t);

        var rows = await host.Get("/api/admin/users/sessions", rotated.AccessToken, admin: true);

        await using var v = t.Verify();
        var hash = Tokens.HashRefreshToken(rotated.RefreshToken);
        var live = await v.AuthSessions.SingleAsync(s => s.RefreshTokenHash == hash);
        Assert.Equal(live.Id, Assert.Single(rows, r => r.IsCurrent).Id);
    }

    [Fact]
    public async Task Without_a_session_claim_nothing_is_current_and_revoke_others_refuses()
    {
        using var t = new TestDb();
        var admin = t.AddUser("20140312");
        var a = Add(t, admin, Guid.NewGuid());
        var b = Add(t, admin, null);
        await using var host = await Host.StartAsync(t);

        Assert.DoesNotContain(await host.Get("/api/admin/users/sessions", Jwt(admin, null)), r => r.IsCurrent);
        var res = await host.Post("/api/admin/users/sessions/revoke-others", Jwt(admin, null), new { });

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.True(await Alive(t, a) && await Alive(t, b));
    }

    [Fact]
    public async Task Revoke_others_with_an_empty_body_keeps_only_the_caller()
    {
        using var t = new TestDb();
        var admin = t.AddUser("20140312");
        var mine = Add(t, admin, Guid.NewGuid());
        var other = Add(t, t.AddUser("20080115"), Guid.NewGuid());
        var noFamily = Add(t, admin, null);
        await using var host = await Host.StartAsync(t);

        var res = await host.Post("/api/admin/users/sessions/revoke-others", Jwt(admin, mine.FamilyId), new { });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True(await Alive(t, mine));
        Assert.False(await Alive(t, other));
        Assert.False(await Alive(t, noFamily));
    }

    [Fact]
    public async Task Revoke_automated_with_an_empty_body_keeps_the_caller_and_people()
    {
        using var t = new TestDb();
        var admin = t.AddUser("20140312");
        var mine = Add(t, admin, Guid.NewGuid(), Headless);
        var bot = Add(t, admin, Guid.NewGuid(), Headless);
        var oldBot = Add(t, admin, null, Headless);
        var human = Add(t, admin, Guid.NewGuid());
        await using var host = await Host.StartAsync(t);

        var res = await host.Post("/api/admin/users/sessions/revoke-automated", Jwt(admin, mine.FamilyId), new { });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True(await Alive(t, mine));
        Assert.True(await Alive(t, human));
        Assert.False(await Alive(t, bot));
        Assert.False(await Alive(t, oldBot));
    }

    /// Tabs opened before this release still post their refresh token; the body never reaches a URL log.
    [Theory]
    [InlineData("revoke-others")]
    [InlineData("revoke-automated")]
    public async Task The_old_post_body_is_still_accepted(string action)
    {
        using var t = new TestDb();
        var admin = t.AddUser("20140312");
        var mine = Add(t, admin, null, Headless, refresh: "mine");
        var bot = Add(t, admin, Guid.NewGuid(), Headless);
        await using var host = await Host.StartAsync(t);

        var res = await host.Post($"/api/admin/users/sessions/{action}", Jwt(admin, null), new { currentRefreshToken = "mine" });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True(await Alive(t, mine));
        Assert.False(await Alive(t, bot));
    }

    // ---- guards: keep refresh tokens out of URLs ----

    [Fact]
    public void No_client_puts_a_refresh_token_in_a_url()
    {
        var root = NotifierLinkTests.RepoRoot();
        var bad = new[] { "src/IPop.Web", "src/IPop.Notifier", "android" }
            .Select(d => Path.Combine(root, d)).Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
            .Where(f => Path.GetExtension(f) is ".razor" or ".cs" or ".js" or ".kt")
            .Where(f => !Regex.IsMatch(f, @"[\\/](bin|obj|build|node_modules)[\\/]|livekit-client|\.min\.js$"))
            .Where(f => Regex.IsMatch(File.ReadAllText(f), "[?&](refreshToken|refresh_token)=", RegexOptions.IgnoreCase))
            .Select(f => Path.GetRelativePath(root, f)).ToList();
        Assert.Empty(bad);
    }

    [Fact]
    public async Task No_get_endpoint_binds_a_refresh_token()
    {
        using var t = new TestDb();
        await using var host = await Host.StartAsync(t);
        var bound = host.Endpoints
            .Where(e => e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true)
            .Where(e => e.Metadata.GetMetadata<MethodInfo>()?.GetParameters().Any(p => IsRefreshToken(p.Name!)) == true)
            .Select(e => e.DisplayName).ToList();
        Assert.Empty(bound);

        // The rest of the API, by source: the host above only maps the admin endpoints.
        var api = Path.Combine(NotifierLinkTests.RepoRoot(), "src", "IPop.Api");
        var inSource = Directory.EnumerateFiles(api, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Regex.IsMatch(f, @"[\\/](bin|obj)[\\/]"))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"MapGet\(\s*""[^""]*"",\s*(?:static\s+)?(?:async\s*)?(?:[\w<>\?]+\s*)?\(([^)]*)\)")
                .Where(m => Regex.IsMatch(m.Groups[1].Value, @"\brefresh_?token\b", RegexOptions.IgnoreCase))
                .Select(_ => Path.GetFileName(f))).ToList();
        Assert.Empty(inSource);
    }

    private static bool IsRefreshToken(string name) =>
        name.Replace("_", "").Equals("refreshToken", StringComparison.OrdinalIgnoreCase);

    /// Kestrel writes "Request starting ... ?token=..." at Information, which is the default when nothing is set.
    [Fact]
    public void The_web_pod_does_not_log_request_urls()
    {
        var yaml = File.ReadAllText(Path.Combine(NotifierLinkTests.RepoRoot(), "deploy", "k8s", "apps", "ipop-base", "config.yaml"));
        var web = yaml[yaml.IndexOf("name: ipop-web-env", StringComparison.Ordinal)..];
        Assert.Contains("Logging__LogLevel__Microsoft.AspNetCore: \"Warning\"", web.Split("\n---")[0]);
    }

    /// The real admin map on a loopback port. A request is signed in by the claims of a real access token.
    private sealed class Host(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public IReadOnlyList<Endpoint> Endpoints => app.Services.GetRequiredService<EndpointDataSource>().Endpoints;

        public static async Task<Host> StartAsync(TestDb t)
        {
            var b = WebApplication.CreateBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Services.AddScoped(_ => new IPopDbContext(t.Options));
            b.Services.AddSingleton<ITokenService>(Tokens);
            foreach (var type in new[] { typeof(IDirectoryChangeNotifier), typeof(IAuditChangeNotifier) })
                b.Services.AddSingleton(type, RemoteAuthHost.Noop.For(type));
            b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TokenClaims>("test", _ => { });
            b.Services.AddAuthorization(o => o.AddPolicy("AdminOnly", p => p.RequireRole("Admin")));
            var app = b.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapAdmin();
            await app.StartAsync();
            return new Host(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
        }

        public async Task<List<Row>> Get(string url, string jwt, bool admin = false)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", jwt) } };
            if (admin) req.Headers.Add("X-Test-Admin", "1");
            var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return (await res.Content.ReadFromJsonAsync<List<Row>>())!;
        }

        public Task<HttpResponseMessage> Post(string url, string jwt, object body) => client.SendAsync(new HttpRequestMessage(HttpMethod.Post, url)
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", jwt) }, Content = JsonContent.Create(body),
        });

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private sealed class TokenClaims(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(Request.Headers.Authorization.ToString()["Bearer ".Length..]);
            var claims = jwt.Claims.ToList();
            if (Request.Headers.ContainsKey("X-Test-Admin")) claims.Add(new Claim(ClaimTypes.Role, "Admin"));
            var id = new ClaimsIdentity(claims, "test", "nik", ClaimTypes.Role);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(id), "test")));
        }
    }
}
