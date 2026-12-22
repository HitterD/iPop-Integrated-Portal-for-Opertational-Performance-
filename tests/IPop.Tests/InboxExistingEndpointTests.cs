using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using IPop.Api.Endpoints;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// POST /api/notifications/v1/inbox/existing through the real route on a loopback host: signed in only, my own rows only,
/// at most 200 ids, and a per-person rate limit.
public class InboxExistingEndpointTests
{
    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(Request.Headers["X-Test-Nik"].ToString() is { Length: > 0 } nik
            ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim("nik", nik)], "test")), "test"))
            : AuthenticateResult.NoResult());
    }

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(TestDb t)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization();
        b.Services.AddRateLimiter(o => { o.RejectionStatusCode = 429; NotificationGatewayEndpoints.AddExistingRateLimit(o); });
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        NotificationGatewayEndpoints.MapInboxExisting(app.MapGroup("/api/notifications/v1"));
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static Task<HttpResponseMessage> Ask(HttpClient c, string? nik, object body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/notifications/v1/inbox/existing") { Content = JsonContent.Create(body) };
        if (nik is not null) req.Headers.Add("X-Test-Nik", nik);
        return c.SendAsync(req);
    }

    private static Guid Copy(TestDb t, NotificationGatewayClient client, Guid user)
    {
        var now = DateTime.UtcNow;
        var r = new NotificationRequest
        {
            Id = Guid.NewGuid(), ClientId = client.Id, IdempotencyKey = Guid.NewGuid().ToString(), Priority = "normal", EventType = "mail.new",
            Title = "T", Body = "B", Status = "delivered", AcceptedAt = now, CreatedAt = now, UpdatedAt = now,
        };
        t.Db.NotificationRequests.Add(r);
        t.Db.NotificationDeliveries.Add(new NotificationDelivery { Id = Guid.NewGuid(), RequestId = r.Id, UserId = user, Status = "delivered", CreatedAt = now, UpdatedAt = now });
        t.Db.SaveChanges();
        return r.Id;
    }

    [Fact]
    public async Task Answers_only_for_my_own_rows_and_at_most_200_ids()
    {
        using var t = new TestDb();
        var client = t.AddNotificationClient("hr", "x");
        var mine = Copy(t, client, t.AddUser("ME-1").Id);
        var theirs = Copy(t, client, t.AddUser("YOU-1").Id);
        var (app, c) = await StartAsync(t);
        try
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Ask(c, null, new { requestIds = new[] { mine } })).StatusCode);
            Assert.Equal([mine], await (await Ask(c, "ME-1", new { requestIds = new[] { mine, theirs, Guid.NewGuid() } })).Content.ReadFromJsonAsync<List<Guid>>());
            Assert.Empty((await (await Ask(c, "ME-1", new { })).Content.ReadFromJsonAsync<List<Guid>>())!);

            Guid[] Many(int n) => [mine, .. Enumerable.Range(1, n - 1).Select(_ => Guid.NewGuid())];
            Assert.Equal([mine], await (await Ask(c, "ME-1", new { requestIds = Many(200) })).Content.ReadFromJsonAsync<List<Guid>>());
            Assert.Equal(HttpStatusCode.BadRequest, (await Ask(c, "ME-1", new { requestIds = Many(201) })).StatusCode);
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task Too_many_calls_are_refused_for_that_person_only()
    {
        using var t = new TestDb();
        t.AddUser("ME-2"); t.AddUser("YOU-2");
        var (app, c) = await StartAsync(t);
        try
        {
            var codes = new List<HttpStatusCode>();
            // Twice the limit plus one: over it even when the minute turns halfway.
            for (var i = 0; i < 2 * NotificationGatewayEndpoints.ExistingPerMinute + 1; i++) codes.Add((await Ask(c, "ME-2", new { })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, codes[NotificationGatewayEndpoints.ExistingPerMinute - 1]);
            Assert.Contains(HttpStatusCode.TooManyRequests, codes);
            Assert.Equal(HttpStatusCode.OK, (await Ask(c, "YOU-2", new { })).StatusCode);
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }
}
