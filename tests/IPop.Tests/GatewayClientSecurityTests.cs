using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Auth;
using IPop.Application.Notifications;
using IPop.Application.Realtime;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Audit 2026-12-23, S5 + S6: what a leaked or careless outside client can do, through the real routes.
public class GatewayClientSecurityTests
{
    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(Request.Headers["X-Test-Role"].ToString() is { Length: > 0 } role
            ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim("nik", "ADM"), new Claim(ClaimTypes.Role, role)], "test")), "test"))
            : AuthenticateResult.NoResult());
    }

    private sealed class CountingHasher : IPasswordHasher
    {
        public int Checks;
        public string Hash(string password) => "h:" + password;
        public bool Verify(string password, string hash) { Interlocked.Increment(ref Checks); return hash == "h:" + password; }
    }

    private sealed class Quiet : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    private class NoRealtime : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a) => Task.CompletedTask;
    }

    private sealed class World : IAsyncDisposable
    {
        public readonly TestDb Db = new();
        public readonly CountingHasher Hasher = new();
        public WebApplication App = default!;
        public HttpClient Http = default!;

        public static async Task<World> StartAsync(int perMinute = 600)
        {
            var w = new World();
            w.Db.AddUser("U1");
            var b = WebApplication.CreateBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Services.AddScoped(_ => new IPopDbContext(w.Db.Options));
            b.Services.AddSingleton<IPasswordHasher>(w.Hasher);
            b.Services.AddSingleton<INotificationRealtimeBroadcaster, Quiet>();
            b.Services.AddSingleton(System.Reflection.DispatchProxy.Create<IRealtime, NoRealtime>());
            b.Services.AddScoped<INotificationGatewayService, NotificationGatewayService>();
            b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
            b.Services.AddAuthorization(o => o.AddPolicy("AdminOnly", p => p.RequireRole("Admin")));
            b.Services.AddRateLimiter(o =>
            {
                o.RejectionStatusCode = 429;
                NotificationGatewayEndpoints.AddExistingRateLimit(o);
                NotificationGatewayEndpoints.AddClientRateLimit(o, perMinute);
            });
            w.App = b.Build();
            w.App.UseAuthentication();
            w.App.UseAuthorization();
            w.App.UseRateLimiter();
            w.App.MapNotificationGateway();
            await w.App.StartAsync();
            w.Http = new HttpClient { BaseAddress = new Uri(w.App.Urls.First() + "/api/notifications/v1/") };
            return w;
        }

        public Task<HttpResponseMessage> Publish(string client, string secret, string type, string? url = null, string? path = null)
        {
            var body = path is null
                ? (object)new { idempotencyKey = Guid.NewGuid().ToString(), priority = "high", eventType = type, title = "T", body = "B", target = new { employeeNik = "U1" }, targetUrl = url }
                : new { userNik = "U1" };
            var req = new HttpRequestMessage(HttpMethod.Post, path ?? "notifications") { Content = JsonContent.Create(body) };
            req.Headers.Add("X-Client-Id", client);
            req.Headers.Add("X-Client-Secret", secret);
            return Http.SendAsync(req);
        }

        public Task<HttpResponseMessage> Admin(HttpMethod m, string path, object? body = null, string role = "Admin")
        {
            var req = new HttpRequestMessage(m, path);
            if (body is not null) req.Content = JsonContent.Create(body);
            req.Headers.Add("X-Test-Role", role);
            return Http.SendAsync(req);
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
            Db.Dispose();
        }
    }

    // A fresh client id per test: the wrong-secret counter is shared by the whole process.
    private static string NewId() => "payroll-" + Guid.NewGuid().ToString("N")[..8];

    [Fact]
    public async Task An_outside_client_cannot_speak_as_an_iPop_module_but_its_own_types_still_work()
    {
        await using var w = await World.StartAsync();
        var (open, wild) = (NewId(), NewId());
        w.Db.AddNotificationClient(open, "h:s");                                 // no list: registered before this rule
        w.Db.AddNotificationClient(wild, "h:s", allowedEventTypes: "*");
        foreach (var id in new[] { open, wild })
        {
            foreach (var type in new[] { "chat.emergency", "Chat.Emergency", " chat.emergency", "chat", "hub.mention", "memo.mandatory", "mail.new", "meeting.invited", "ticket.assigned", "system.ops" })
                Assert.Equal(HttpStatusCode.UnprocessableEntity, (await w.Publish(id, "s", type)).StatusCode);
            foreach (var type in new[] { "payroll.ready", "approval.requested", "hris.leave", "chatbot.reply" })
                Assert.Equal(HttpStatusCode.Accepted, (await w.Publish(id, "s", type)).StatusCode);
        }
        Assert.DoesNotContain(w.Db.Verify().NotificationRequests, r => r.EventType.ToLower().Contains("emergency"));
    }

    [Fact]
    public async Task Job_titles_and_the_important_only_list_are_for_admins_only()
    {
        await using var w = await World.StartAsync();
        var u = w.Db.AddUser("ADM");   // the signed-in person of TestAuth
        u.HrisPosition = "PLANT MANAGER"; w.Db.Db.SaveChanges();
        foreach (var (m, path) in new[] { (HttpMethod.Get, "admin/important-only"), (HttpMethod.Put, $"admin/important-only/{u.Id}"), (HttpMethod.Delete, $"admin/important-only/{u.Id}") })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await w.Admin(m, path, m == HttpMethod.Put ? new { auto = true } : null, "Employee")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await w.Http.SendAsync(new HttpRequestMessage(m, path))).StatusCode);
        }
        var list = await (await w.Admin(HttpMethod.Get, "admin/important-only")).Content.ReadAsStringAsync();
        Assert.Contains("PLANT MANAGER", list);
        Assert.Contains("\"enabled\":false", list);
        Assert.DoesNotContain("nik", list, StringComparison.OrdinalIgnoreCase);
        foreach (var path in new[] { "preferences/focus", "sender-rules", "groups", "inbox" })
        {
            var mine = await w.Admin(HttpMethod.Get, path, role: "Employee");
            Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
            Assert.DoesNotContain("PLANT MANAGER", await mine.Content.ReadAsStringAsync());
        }
    }

    [Theory]
    [InlineData("chat.emergency", HttpStatusCode.UnprocessableEntity, 1)]
    [InlineData("payroll.ready", HttpStatusCode.OK, 2)]
    public async Task Retry_refuses_a_module_type_sent_before_the_rule(string type, HttpStatusCode expected, int attempts)
    {
        await using var w = await World.StartAsync();
        var id = NewId();
        var c = w.Db.AddNotificationClient(id, "h:s");
        var now = DateTime.UtcNow;
        var r = new IPop.Core.Entities.NotificationRequest { Id = Guid.NewGuid(), ClientId = c.Id, IdempotencyKey = "k", Priority = "high", EventType = type,
            Title = "T", Body = "B", Status = "failed", AcceptedAt = now, CreatedAt = now, UpdatedAt = now };
        w.Db.Db.NotificationRequests.Add(r);
        w.Db.Db.NotificationDeliveries.Add(new IPop.Core.Entities.NotificationDelivery { Id = Guid.NewGuid(), RequestId = r.Id, AttemptCount = 1,
            UserId = w.Db.Db.Users.Single(u => u.Nik == "U1").Id, Status = "failed", CreatedAt = now, UpdatedAt = now });
        w.Db.Db.SaveChanges();
        Assert.Equal(expected, (await w.Publish(id, "s", "", path: $"notifications/{r.Id}/retry")).StatusCode);
        Assert.Equal(attempts, w.Db.Verify().NotificationDeliveries.Single().AttemptCount);
    }

    [Fact]
    public async Task IPop_modules_still_publish_their_own_types()
    {
        await using var w = await World.StartAsync();
        using var scope = w.App.Services.CreateScope();
        var r = await scope.ServiceProvider.GetRequiredService<INotificationGatewayService>()
            .PublishInternalAsync("hub", "hub.mention", "T", "B", new NotificationTarget(EmployeeNik: "U1"), targetUrl: "/hub/1");
        Assert.True(r.Success);
        Assert.Equal("/hub/1", Assert.Single(w.Db.Verify().NotificationRequests).TargetUrl);
    }

    [Theory]
    [InlineData("/news", "/news", false)]
    [InlineData(null, null, false)]
    [InlineData("https://evil.test/slip", null, true)]
    [InlineData("//evil.test", null, true)]
    [InlineData("/\\evil.test", null, true)]
    [InlineData("javascript:alert(1)", null, true)]
    public async Task Only_a_path_inside_iPop_is_stored_and_the_client_is_told(string? url, string? stored, bool ignored)
    {
        await using var w = await World.StartAsync();
        var id = NewId();
        w.Db.AddNotificationClient(id, "h:s");
        var res = await w.Publish(id, "s", "payroll.ready", url);
        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        Assert.Equal(ignored, (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("targetUrlIgnored").GetBoolean());
        Assert.Equal(stored, Assert.Single(w.Db.Verify().NotificationRequests).TargetUrl);
    }

    [Fact]
    public async Task Publish_and_retry_share_a_limit_per_address_before_the_secret_is_checked()
    {
        await using var w = await World.StartAsync(perMinute: 3);
        var id = NewId();
        w.Db.AddNotificationClient(id, "h:s");
        var retry = $"notifications/{Guid.NewGuid()}/retry";
        Assert.Equal(HttpStatusCode.Accepted, (await w.Publish(id, "s", "payroll.ready")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Publish(id, "s", "", path: retry)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Publish(id, "s", "", path: retry)).StatusCode);
        var before = w.Hasher.Checks;
        Assert.Equal(HttpStatusCode.TooManyRequests, (await w.Publish(id, "s", "", path: retry)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await w.Publish(id, "s", "payroll.ready")).StatusCode);
        Assert.Equal(before, w.Hasher.Checks);
    }

    [Fact]
    public async Task Guessing_a_secret_stops_after_ten_tries_and_leaves_other_clients_alone()
    {
        await using var w = await World.StartAsync();
        var (id, other) = (NewId(), NewId());
        w.Db.AddNotificationClient(id, "h:s");
        w.Db.AddNotificationClient(other, "h:s");
        for (var i = 0; i < 10; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await w.Publish(id, "wrong" + i, "payroll.ready")).StatusCode);
        var before = w.Hasher.Checks;
        Assert.Equal(HttpStatusCode.TooManyRequests, (await w.Publish(id, "s", "payroll.ready")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await w.Publish(id, "x", "", path: $"notifications/{Guid.NewGuid()}/retry")).StatusCode);
        Assert.Equal(before, w.Hasher.Checks);
        Assert.Equal(HttpStatusCode.Accepted, (await w.Publish(other, "s", "payroll.ready")).StatusCode);
    }

    [Fact]
    public async Task An_admin_can_switch_a_client_off_and_give_it_a_new_secret()
    {
        await using var w = await World.StartAsync();
        var id = NewId();
        var c = w.Db.AddNotificationClient(id, "h:s");

        Assert.Equal(HttpStatusCode.Forbidden, (await w.Admin(HttpMethod.Put, $"clients/{c.Id}/active", new { isActive = false }, "Employee")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Admin(HttpMethod.Post, $"clients/{c.Id}/secret", role: "Employee")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await w.Admin(HttpMethod.Put, $"clients/{c.Id}/active", new { isActive = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await w.Publish(id, "s", "payroll.ready")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await w.Admin(HttpMethod.Put, $"clients/{c.Id}/active", new { isActive = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await w.Publish(id, "s", "payroll.ready")).StatusCode);

        var res = await w.Admin(HttpMethod.Post, $"clients/{c.Id}/secret");
        var secret = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
        Assert.Equal(64, secret.Length);
        Assert.Equal(HttpStatusCode.Unauthorized, (await w.Publish(id, "s", "payroll.ready")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await w.Publish(id, secret, "payroll.ready")).StatusCode);

        var db = w.Db.Verify();
        Assert.NotNull(db.NotificationGatewayClients.Single(x => x.Id == c.Id).SecretRotatedAt);
        Assert.Equal(["admin.gateway.activate", "admin.gateway.deactivate", "admin.gateway.secret"], db.AuditLogs.Select(a => a.Action).ToList().Order());
        Assert.DoesNotContain(db.AuditLogs.ToList(), a => JsonSerializer.Serialize(new { a.Action, a.EntityId }).Contains(secret));
    }

    [Fact]
    public async Task IPops_own_clients_cannot_be_switched_off_or_signed_in_to()
    {
        await using var w = await World.StartAsync();
        var hub = w.Db.AddNotificationClient("hub", GatewayModules.InternalSecret, allowedEventTypes: "*");
        Assert.Equal(HttpStatusCode.Conflict, (await w.Admin(HttpMethod.Put, $"clients/{hub.Id}/active", new { isActive = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await w.Admin(HttpMethod.Post, $"clients/{hub.Id}/secret")).StatusCode);
        var row = w.Db.Verify().NotificationGatewayClients.Single(x => x.Id == hub.Id);
        Assert.True(row.IsActive);
        Assert.Equal(GatewayModules.InternalSecret, row.SecretHash);
        Assert.True((await (await w.Admin(HttpMethod.Get, "clients")).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items")[0].GetProperty("isInternal").GetBoolean());
    }

    [Theory]
    [InlineData("chat", null, "reserved_client")]
    [InlineData("Hub", null, "reserved_client")]
    [InlineData("payroll", "payroll.ready, chat.emergency", "reserved_event_type")]
    public async Task A_new_client_cannot_take_a_module_name(string id, string? types, string code)
    {
        await using var w = await World.StartAsync();
        var res = await w.Admin(HttpMethod.Post, "clients", new { clientId = id, secret = "s", allowedEventTypes = types });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal(code, (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Created, (await w.Admin(HttpMethod.Post, "clients", new { clientId = "payroll", secret = "s", allowedEventTypes = "payroll.ready" })).StatusCode);
    }
}
