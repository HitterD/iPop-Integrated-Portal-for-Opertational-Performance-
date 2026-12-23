using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace IPop.Tests;

/// The real Android release endpoints on a loopback port with the same JWT bearer rules as Program.cs
/// (issuer, audience, lifetime, AdminOnly role policy), the TestDb as database and a temp folder as /data/android.
/// Also maps the unchanged /api/app/android/latest (PushEndpoints) to prove the old apps keep working.
public sealed class AndroidReleaseHost : IAsyncDisposable
{
    public const string Key = "android-release-test-key-0123456789-0123456789";
    private readonly WebApplication app;
    public HttpClient Client { get; }
    public string Dir { get; }
    public string ReleasePath => Path.Combine(Dir, "release.json");

    private AndroidReleaseHost(WebApplication app, HttpClient client, string dir) { this.app = app; Client = client; Dir = dir; }

    public static async Task<AndroidReleaseHost> StartAsync(TestDb t, IPop.Infrastructure.Notifications.Push.PushOptions? push = null,
        IPop.Infrastructure.Notifications.Push.FcmOptions? fcm = null, string? trustedProxy = null, int actionsPerMinute = 1000)
    {
        var dir = Directory.CreateTempSubdirectory("ipop-android-").FullName;
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AndroidApp:ReleasePath"] = Path.Combine(dir, "release.json"),
            ["Notifier:TrustedProxies:0"] = trustedProxy ?? "127.0.0.1",
            ["AndroidApp:LatestPath"] = Path.Combine(dir, "latest.json"),
        });
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        // MapPush (only for the unchanged /api/app/android/latest) binds these when it builds its other routes.
        b.Services.AddSingleton(fcm ?? new IPop.Infrastructure.Notifications.Push.FcmOptions());
        b.Services.AddSingleton(push ?? new IPop.Infrastructure.Notifications.Push.PushOptions());
        b.Services.AddSingleton<IPop.Infrastructure.Notifications.Push.PushQueue>();
        b.Services.AddSingleton(typeof(IPop.Application.Calls.ICallService), RemoteAuthHost.Noop.For(typeof(IPop.Application.Calls.ICallService)));
        b.Services.AddDataProtection();
        b.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = 429;
            Microsoft.AspNetCore.RateLimiting.RateLimiterOptionsExtensions.AddFixedWindowLimiter(o, "push-action", w => { w.PermitLimit = actionsPerMinute; w.Window = TimeSpan.FromMinutes(1); });
            PushEndpoints.AddTabRateLimit(o, perMinute: 5);
        });
        b.Services.AddSignalR();
        b.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
            o.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, ValidIssuer = "ipop", ValidAudience = "ipop",
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), ClockSkew = TimeSpan.Zero,
            });
        b.Services.AddAuthorization(o => o.AddPolicy("AdminOnly", p => p.RequireRole("Admin")));
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapAndroidRelease();
        app.MapPush();   // /api/app/android/latest; PushEndpointHostTests also registers devices through it
        await app.StartAsync();
        return new AndroidReleaseHost(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) }, dir);
    }

    public static string Token(string nik, bool admin = false, string? key = null, DateTime? expires = null, Guid? family = null)
    {
        var claims = new List<Claim> { new("sub", Guid.NewGuid().ToString()), new("nik", nik) };
        if (family is { } f) claims.Add(new Claim("sfam", f.ToString()));
        if (admin) claims.Add(new Claim(ClaimTypes.Role, "Admin"));
        var jwt = new JwtSecurityToken("ipop", "ipop", claims, DateTime.UtcNow.AddMinutes(-10), expires ?? DateTime.UtcNow.AddMinutes(10),
            new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key ?? Key)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }

    public Task<HttpResponseMessage> Send(HttpMethod method, string path, string? bearer = null, object? body = null)
    {
        var req = new HttpRequestMessage(method, path);
        if (bearer is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body is not null) req.Content = System.Net.Http.Json.JsonContent.Create(body);
        return Client.SendAsync(req);
    }

    /// Writes release.json the way the operator tooling does (payload is a string, sig is a string).
    public void WriteRelease(string? stablePayload, string? stableSig, string? pilotPayload = null, string? pilotSig = null)
    {
        object? M(string? p, string? s) => p is null ? null : new { payload = p, sig = s };
        File.WriteAllText(ReleasePath, JsonSerializer.Serialize(new { stable = M(stablePayload, stableSig), pilot = M(pilotPayload, pilotSig) }));
    }

    /// A canonical-looking payload with awkward characters on purpose: unusual spacing, a quote, a newline, non-ASCII, markup.
    public static string Payload(string channel, int code, string name, bool mandatory = false) =>
        "{ \"package\":\"id.co.santos.ipop\",\"channel\":\"" + channel + "\",\"versionCode\":" + code + ",\"versionName\":\"" + name + "\","
        + "\"sha256\":\"" + new string('a', 64) + "\",\"sizeBytes\":12345678,\"url\":\"/download/android/ipop-" + code + ".apk\","
        + "\"mandatory\":" + (mandatory ? "true" : "false") + ",\"minSupported\":4,"
        + "\"notes\":[\"Caf\u00e9 \\\"fix\\\" <b>+1</b>\",\"two\\nlines\"],\"signedAt\":\"2026-12-16T01:00:00Z\",\"expiresAt\":\"2027-03-16T01:00:00Z\" }";

    public static string Sig(string seed) => Convert.ToBase64String(Encoding.UTF8.GetBytes("sig-" + seed + "+/=="));

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
        try { Directory.Delete(Dir, true); } catch (IOException) { }
    }
}
