using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Search;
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

/// GET /api/chat/people through the real endpoint map on a loopback host (the repo has no WebApplicationFactory; same seam as
/// RemoteAuthHost): auth, the 2-character minimum, normalised query, pageSize clamp, and the JSON a client really receives.
/// The group here has RequireAuthorization only; the chat.read permission filter of /api/chat is not under test.
public class ChatPeopleEndpointTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(TestDb t)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization();
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        ChatPeopleEndpoints.Map(app.MapGroup("/api/chat").RequireAuthorization());
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static Task<HttpResponseMessage> Get(HttpClient c, string path, string? nik)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        if (nik is not null) req.Headers.Add("X-Test-Nik", nik);
        return c.SendAsync(req);
    }

    private static User P(TestDb t, string nik, string name, string email)
    {
        var u = t.AddUser(nik); u.Name = name; u.Email = email; t.Db.SaveChanges(); return u;
    }

    [Fact]
    public async Task Rejects_anonymous_short_queries_and_serves_a_real_page_with_the_clamped_size()
    {
        using var t = new TestDb();
        t.AddUser("ME-1");
        for (var i = 0; i < 60; i++) P(t, $"EP{i:000}", $"Ratna Person {i:000}", $"person{i:000}@ipop.co.id");
        var (app, c) = await StartAsync(t);
        try
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Get(c, "/api/chat/people?q=ratna", null)).StatusCode);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Get(c, "/api/chat/people?q=r", "ME-1")).StatusCode);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Get(c, "/api/chat/people?q=%20%20r%20%20", "ME-1")).StatusCode);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Get(c, "/api/chat/people", "ME-1")).StatusCode);

            var def = await Read(await Get(c, "/api/chat/people?q=ratna", "ME-1"));
            Assert.Equal((20, 60, true), (def.GetProperty("items").GetArrayLength(), def.GetProperty("total").GetInt32(), def.GetProperty("hasMore").GetBoolean()));

            var big = await Read(await Get(c, "/api/chat/people?q=ratna&pageSize=500", "ME-1"));
            Assert.Equal(PeopleSearch.MaxPageSize, big.GetProperty("items").GetArrayLength());
            Assert.Equal(PeopleSearch.MaxPageSize, big.GetProperty("pageSize").GetInt32());

            var tiny = await Read(await Get(c, "/api/chat/people?q=ratna&pageSize=0&page=-3", "ME-1"));
            Assert.Equal((1, 1, 1), (tiny.GetProperty("items").GetArrayLength(), tiny.GetProperty("pageSize").GetInt32(), tiny.GetProperty("page").GetInt32()));

            var last = await Read(await Get(c, "/api/chat/people?q=ratna&page=3&pageSize=25", "ME-1"));
            Assert.Equal((10, false), (last.GetProperty("items").GetArrayLength(), last.GetProperty("hasMore").GetBoolean()));
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task The_wire_json_has_no_nik_for_an_ordinary_user_and_has_it_for_an_admin_and_the_query_is_normalised()
    {
        using var t = new TestDb();
        t.AddUser("ME-2");
        t.AddAdmin("ADM-2");
        P(t, "SECRET-7741", "Ratna Dewi", "ratna.dewi@ipop.co.id");
        var (app, c) = await StartAsync(t);
        try
        {
            // double spaces and a huge tail are tolerated: "ratna   dewi" still finds "Ratna Dewi"
            var ordinary = await (await Get(c, "/api/chat/people?q=ratna%20%20%20dewi", "ME-2")).Content.ReadAsStringAsync();
            Assert.DoesNotContain("SECRET-7741", ordinary);
            Assert.Contains("\"nik\":null", ordinary);
            Assert.Contains("Ratna Dewi", ordinary);

            var asAdmin = await (await Get(c, "/api/chat/people?q=ratna%20%20%20dewi", "ADM-2")).Content.ReadAsStringAsync();
            Assert.Contains("SECRET-7741", asAdmin);

            var longQuery = "ratna" + new string('x', 400);
            Assert.Equal(HttpStatusCode.OK, (await Get(c, $"/api/chat/people?q={longQuery}", "ME-2")).StatusCode);
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    private static async Task<JsonElement> Read(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return JsonSerializer.Deserialize<JsonElement>(await r.Content.ReadAsStringAsync(), Web);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Nik", out var nik)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new("nik", nik.ToString()), new(ClaimTypes.Name, nik.ToString()) };
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), "test")));
        }
    }
}
