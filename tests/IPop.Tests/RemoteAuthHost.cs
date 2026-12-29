using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using IPop.Api.Endpoints;
using IPop.Application.Calls;
using IPop.Application.Settings;
using IPop.Infrastructure.Auth;
using IPop.Infrastructure.Calls;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Settings;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPop.Tests;

/// The real Remote* and Notifier endpoint maps hosted on a loopback port (the repo has no WebApplicationFactory):
/// requests carry "X-Test-Nik" (+ "X-Test-Admin: 1") and are signed in by a test scheme; the database is the TestDb.
/// Services the authorization paths never reach are no-op proxies.
public sealed class RemoteAuthHost : IAsyncDisposable
{
    private readonly WebApplication app;
    public HttpClient Client { get; }

    private RemoteAuthHost(WebApplication app, HttpClient client) { this.app = app; Client = client; }

    public static async Task<RemoteAuthHost> StartAsync(TestDb t)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Calls:LiveKit:ApiKey"] = "test-key",
            ["Calls:LiveKit:ApiSecret"] = "test-secret-123456789012345678901234",
            ["Calls:LiveKit:Url"] = "wss://livekit.test.local",
        });
        var s = b.Services;
        s.AddScoped(_ => new IPopDbContext(t.Options));
        s.AddScoped<ISettings, DbSettings>();
        s.AddSingleton<ILiveKitTokenService, LiveKitTokenService>();
        s.AddSingleton<IPop.Application.Auth.IPasswordHasher, Argon2PasswordHasher>();
        s.AddSignalR();
        s.AddSingleton<IPop.Api.Notifier.NotifierReleases>();
        foreach (var type in new[]
                 {
                     typeof(IPop.Infrastructure.Calls.ILiveKitRoomAdmin), typeof(IPop.Application.Notifications.INotificationGatewayService),
                     typeof(IPop.Application.Attachments.IAttachmentStore), typeof(IPop.Application.Documents.IWordDocumentService),
                     typeof(IPop.Application.Documents.IPresentationService), typeof(IPop.Application.Documents.ISpreadsheetService),
                     typeof(IPop.Application.Auth.ITokenService), typeof(IPop.Application.Auth.IAuthWorkflow),
                 })
            s.AddSingleton(type, Noop.For(type));
        s.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        s.AddAuthorization();
        s.AddRateLimiter(o =>
        {
            foreach (var name in new[] { RemoteEndpoints.ConnectRateLimitPolicy, IPop.Api.Notifier.NotifierDeviceLogs.RateLimitPolicy })
                o.AddPolicy(name, _ => System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("all"));
        });
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapRemote();
        app.MapRemoteAdmin();
        app.MapRemoteMachines();
        app.MapNotifier();
        IPop.Api.Notifier.NotifierLinkEndpoints.MapNotifierLink(app);
        await app.StartAsync();
        var url = app.Urls.First();
        return new RemoteAuthHost(app, new HttpClient { BaseAddress = new Uri(url) });
    }

    /// A request as <paramref name="nik"/> (Admin role when <paramref name="admin"/>).
    public Task<HttpResponseMessage> Send(HttpMethod method, string path, string nik, bool admin = false, object? body = null)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Add("X-Test-Nik", nik);
        if (admin) req.Headers.Add("X-Test-Admin", "1");
        if (body is not null) req.Content = JsonContent.Create(body);
        else if (method != HttpMethod.Get && method != HttpMethod.Delete) req.Content = JsonContent.Create(new { });
        return Client.SendAsync(req);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
    }

    internal sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Nik", out var nik)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new("nik", nik.ToString()), new(ClaimTypes.Name, nik.ToString()) };
            if (Request.Headers.ContainsKey("X-Test-Admin")) claims.Add(new Claim(ClaimTypes.Role, "Admin"));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), "test")));
        }
    }

    /// Returns defaults (completed tasks) for every call: a service the tested paths must not depend on.
    public class Noop : DispatchProxy
    {
        public static object For(Type t) => typeof(DispatchProxy).GetMethod(nameof(DispatchProxy.Create), 2, Type.EmptyTypes)!
            .MakeGenericMethod(t, typeof(Noop)).Invoke(null, null)!;

        protected override object? Invoke(MethodInfo? m, object?[]? args)
        {
            var r = m!.ReturnType;
            if (r == typeof(Task)) return Task.CompletedTask;
            if (r == typeof(ValueTask)) return ValueTask.CompletedTask;
            if (r.IsGenericType && r.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var inner = r.GetGenericArguments()[0];
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, [inner.IsValueType ? Activator.CreateInstance(inner) : null]);
            }
            return r.IsValueType && r != typeof(void) ? Activator.CreateInstance(r) : null;
        }
    }
}
