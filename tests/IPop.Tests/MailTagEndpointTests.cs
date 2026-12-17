using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using IPop.Api.Endpoints;
using IPop.Application.Mail;
using IPop.Application.Rbac;
using IPop.Infrastructure.Mail;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using MailEntity = IPop.Core.Entities.Mail;

namespace IPop.Tests;

/// The tag endpoints on a loopback host (same seam as ChatPeopleEndpointTests): the Admin-only policy and per-user privacy.
public sealed class MailTagEndpointTests
{
    [Fact]
    public async Task Official_tag_management_is_for_admins_only_and_personal_tags_stay_private()
    {
        using var t = new TestDb();
        var admin = t.AddUser("ADM"); var user = t.AddUser("USR"); var other = t.AddUser("OTH");
        await using var host = await Host.StartAsync(t);
        var kpi = (await MailTagCatalog.OfficialAsync(t.Db, false, default)).First(x => x.Name == "KPI");

        // A normal user: refused on every admin call, nothing changes.
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Send(HttpMethod.Get, "/api/admin/mail/tags", user.Id, "User")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Send(HttpMethod.Post, "/api/admin/mail/tags", user.Id, "User", new { name = "HACK", color = "#3a86c8" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Send(HttpMethod.Put, $"/api/admin/mail/tags/{kpi.Id}", user.Id, "User", new { isActive = false })).StatusCode);
        // Not signed in at all.
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Send(HttpMethod.Get, "/api/admin/mail/tags", null, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Send(HttpMethod.Get, "/api/mail/tags", null, null)).StatusCode);
        Assert.True(t.Verify().MailTags.Single(x => x.Id == kpi.Id).IsActive);
        Assert.DoesNotContain(t.Verify().MailTags, x => x.Name == "HACK");

        // An admin can.
        Assert.Equal(HttpStatusCode.OK, (await host.Send(HttpMethod.Get, "/api/admin/mail/tags", admin.Id, "Admin")).StatusCode);
        var made = await host.Send(HttpMethod.Post, "/api/admin/mail/tags", admin.Id, "Admin", new { name = "FINANCE", description = "Money", color = "#8a5fd0" });
        Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Send(HttpMethod.Put, $"/api/admin/mail/tags/{kpi.Id}", admin.Id, "Admin", new { isActive = false })).StatusCode);
        Assert.False(t.Verify().MailTags.Single(x => x.Id == kpi.Id).IsActive);
        Assert.Equal(["admin.mail-tag.create", "admin.mail-tag.update"], t.Verify().AuditLogs.Where(l => l.Entity == "MailTag").OrderBy(l => l.CreatedAt).Select(l => l.Action).ToArray());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.Send(HttpMethod.Post, "/api/admin/mail/tags", admin.Id, "Admin", new { name = "bad_name", color = "#8a5fd0" })).StatusCode);

        // Users manage their own tags; another user never sees or touches them.
        var mine = await host.Send(HttpMethod.Post, "/api/mail/tags", user.Id, "User", new { name = "Team", color = "#d19a2a" });
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
        var mineTag = (await mine.Content.ReadFromJsonAsync<MailTagDto>())!;
        var otherView = await (await host.Send(HttpMethod.Get, "/api/mail/tags", other.Id, "User")).Content.ReadFromJsonAsync<MailTagListDto>();
        Assert.Empty(otherView!.Mine);
        Assert.DoesNotContain(otherView.Official, x => x.Name == "KPI");   // admin switched it off for everyone
        Assert.Contains(otherView.Official, x => x.Name == "FINANCE");
        Assert.Equal(HttpStatusCode.NotFound, (await host.Send(HttpMethod.Delete, $"/api/mail/tags/{mineTag.Id}", other.Id, "User")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Send(HttpMethod.Put, $"/api/mail/tags/{mineTag.Id}", other.Id, "User", new { name = "Mine" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Send(HttpMethod.Delete, $"/api/mail/tags/{mineTag.Id}", user.Id, "User")).StatusCode);
    }

    private sealed class Host(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public static async Task<Host> StartAsync(TestDb t)
        {
            var b = WebApplication.CreateBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Services.AddScoped(_ => new IPopDbContext(t.Options));
            b.Services.AddScoped<MailTagManager>();
            b.Services.AddSingleton<IPermissionEvaluator, AllowAll>();
            b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
            b.Services.AddAuthorization(o => o.AddPolicy("AdminOnly", p => p.RequireRole("Admin")));   // as in Program.cs
            var app = b.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapMailTags();
            await app.StartAsync();
            return new Host(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
        }

        public Task<HttpResponseMessage> Send(HttpMethod method, string path, Guid? userId, string? role, object? body = null)
        {
            var req = new HttpRequestMessage(method, path);
            if (userId is not null) { req.Headers.Add("X-Test-Sub", userId.Value.ToString()); req.Headers.Add("X-Test-Role", role); }
            if (body is not null) req.Content = JsonContent.Create(body);
            return client.SendAsync(req);
        }

        public async ValueTask DisposeAsync() { client.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Sub", out var sub)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, sub.ToString()), new(ClaimTypes.Role, Request.Headers["X-Test-Role"].ToString()), new("nik", "N-" + sub.ToString()[..8]) };
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), "test")));
        }
    }
}
