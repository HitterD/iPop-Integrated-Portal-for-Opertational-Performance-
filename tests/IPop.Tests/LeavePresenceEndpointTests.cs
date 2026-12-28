using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Api.Presence;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using static IPop.Tests.LeavePresenceTests;

namespace IPop.Tests;

/// #206 part 2 through the real presence endpoints on a loopback host (same seam as ChatPeopleEndpointTests) and the
/// Directory cores: "leave" + backOn in beat / status / people, the presenceChanged broadcast, Directory status, sort
/// and counts, and no NIK or position in the new payloads.
public class LeavePresenceEndpointTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static DateTime Day(int offset) => DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(offset), DateTimeKind.Utc);

    internal static async Task<(WebApplication App, HttpClient Client, FakeRealtime Rt)> StartAsync(TestDb t)
    {
        var rt = new FakeRealtime();
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        b.Services.AddMemoryCache();
        b.Services.AddScoped<ICalendarLeaveService, CalendarLeaveLookup>();
        b.Services.AddSingleton<IRealtime>(rt);
        b.Services.AddSingleton<PresenceBroadcaster>();
        b.Services.AddSingleton<PresenceDevices>();
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization();
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapPresence();
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) }, rt);
    }

    internal static async Task<JsonElement> Send(HttpClient c, HttpMethod method, string path, string nik, object? body = null)
    {
        var req = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        req.Headers.Add("X-Test-Nik", nik);
        var res = await c.SendAsync(req);
        res.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<JsonElement>(await res.Content.ReadAsStringAsync(), Web);
    }

    /// Covers today in every zone from UTC-12 to UTC+14 (all-day, so back-on is at least two days away).
    private static void OnLeaveNow(TestDb t, Guid owner) => Leave(t, owner, Day(-2), Day(3));

    [Fact]
    public async Task Beat_status_and_people_report_leave_with_back_on_and_restore_busy_afterwards()
    {
        using var t = new TestDb();
        var me = t.AddUser("L1");
        var colleague = t.AddUser("L2");
        var other = t.AddUser("L3");
        OnLeaveNow(t, me.Id);
        var (app, c, rt) = await StartAsync(t);
        try
        {
            var beat = await Send(c, HttpMethod.Post, "/api/presence/beat", "L1", new { idle = false });
            Assert.Equal("leave", beat.GetProperty("status").GetString());
            var backOn = DateOnly.Parse(beat.GetProperty("backOn").GetString()!);
            Assert.True(backOn >= DateOnly.FromDateTime(Day(3)));
            Assert.Contains(rt.Sent, s => s.Evt == RealtimeEvents.PresenceChanged && s.Args.SequenceEqual(new object?[] { "L1", "leave" }));
            // Item 230 step B: the same change keyed by user id, with no NIK in the payload.
            Assert.Contains(rt.Sent, s => s.Evt == RealtimeEvents.PresenceChangedById && s.Args.SequenceEqual(new object?[] { me.Id, "leave" }));
            Assert.DoesNotContain(rt.Sent, s => s.Evt == RealtimeEvents.PresenceChangedById && s.Args.Contains("L1"));

            // Manual Busy while on leave: stored, but leave shows.
            var busy = await Send(c, HttpMethod.Post, "/api/presence/status", "L1", new { status = "busy" });
            Assert.Equal("leave", busy.GetProperty("status").GetString());

            var plain = await Send(c, HttpMethod.Post, "/api/presence/beat", "L2", new { idle = false });
            Assert.Equal("on", plain.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, plain.GetProperty("backOn").ValueKind);

            var people = await Send(c, HttpMethod.Get, $"/api/presence/people?ids={me.Id},{colleague.Id},{other.Id},nope", "L2");
            var byId = people.EnumerateArray().ToDictionary(p => p.GetProperty("userId").GetGuid());
            Assert.Equal(3, byId.Count);
            Assert.Equal(("leave", backOn.ToString("yyyy-MM-dd")), (byId[me.Id].GetProperty("status").GetString(), byId[me.Id].GetProperty("backOn").GetString()));
            Assert.Equal("on", byId[colleague.Id].GetProperty("status").GetString());
            Assert.Equal(("off", JsonValueKind.Null), (byId[other.Id].GetProperty("status").GetString(), byId[other.Id].GetProperty("backOn").ValueKind));
            foreach (var p in byId.Values)
                Assert.Equal(["userId", "status", "backOn"], p.EnumerateObject().Select(x => x.Name).ToArray());   // no nik, no position

            // Leave deleted (cache dropped as a calendar write does): Busy is back.
            t.Db.CalendarEvents.RemoveRange(t.Db.CalendarEvents.Where(e => e.OwnerId == me.Id));
            t.Db.SaveChanges();
            using (var scope = app.Services.CreateScope()) scope.ServiceProvider.GetRequiredService<ICalendarLeaveService>().Invalidate();
            var after = await Send(c, HttpMethod.Post, "/api/presence/beat", "L1", new { idle = false });
            Assert.Equal(("busy", JsonValueKind.Null), (after.GetProperty("status").GetString(), after.GetProperty("backOn").ValueKind));
            Assert.Contains(rt.Sent, s => s.Args.SequenceEqual(new object?[] { "L1", "busy" }));
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); c.Dispose(); }
    }

    [Fact]
    public async Task Signing_out_while_on_leave_stays_leave()
    {
        using var t = new TestDb();
        var me = t.AddUser("L1");
        OnLeaveNow(t, me.Id);
        var (app, c, _) = await StartAsync(t);
        try
        {
            await Send(c, HttpMethod.Post, "/api/presence/beat", "L1", new { idle = false, device = "d1" });
            var left = await Send(c, HttpMethod.Post, "/api/presence/leave", "L1", new { idle = false, device = "d1" });
            Assert.Equal("leave", left.GetProperty("status").GetString());
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); c.Dispose(); }
    }

    [Fact]
    public async Task Directory_shows_leave_sorts_it_before_off_filters_it_and_counts_it_once()
    {
        using var t = new TestDb();
        var now = DateTime.UtcNow;
        var on = t.AddUser("D1"); on.PresenceLastSeenAt = now;
        var away = t.AddUser("D2"); away.PresenceLastSeenAt = now; away.PresenceIsIdle = true;
        var leaveOnline = t.AddUser("D3"); leaveOnline.PresenceLastSeenAt = now;
        var leaveOffline = t.AddUser("D4");
        var off = t.AddUser("D5");
        var priv = t.AddUser("D6");
        t.Db.SaveChanges();
        OnLeaveNow(t, leaveOnline.Id);
        OnLeaveNow(t, leaveOffline.Id);
        Leave(t, priv.Id, Day(-2), Day(3), vis: CalendarVisibility.Private);

        var page = await DirectoryEndpoints.EmployeesCore(null, null, null, null, null, null, null, null, 1, 50, null, t.Db, default);
        var status = page.Items.ToDictionary(e => e.Nik, e => (e.Status, e.BackOn));
        Assert.Equal("leave", status["D3"].Status);
        Assert.Equal("leave", status["D4"].Status);
        Assert.NotNull(status["D4"].BackOn);
        Assert.Equal(("off", (DateOnly?)null), status["D6"]);
        Assert.Equal(("on", (DateOnly?)null), status["D1"]);
        Assert.All(page.Items, e => Assert.Null(e.Position));

        var sorted = await DirectoryEndpoints.FilteredEmployeesCore(null, null, null, null, null, null, "status", false, null, t.Db, default);
        Assert.Equal(["on", "away", "leave", "leave", "off", "off"], sorted.Select(e => e.Status).ToArray());

        var filtered = await DirectoryEndpoints.EmployeesCore(null, null, null, null, "leave", null, null, null, 1, 50, null, t.Db, default);
        Assert.Equal(["D3", "D4"], filtered.Items.Select(e => e.Nik).Order().ToArray());
        var offOnly = await DirectoryEndpoints.EmployeesCore(null, null, null, null, "off", null, null, null, 1, 50, null, t.Db, default);
        Assert.Equal(["D5", "D6"], offOnly.Items.Select(e => e.Nik).Order().ToArray());

        var counts = await DirectoryEndpoints.GetPresenceCountsCore(t.Db, default);
        Assert.Equal((6, 1, 0, 1, 2, 2), (counts.All, counts.Online, counts.Busy, counts.Away, counts.Offline, counts.OnLeave));
        Assert.Equal(counts.All, counts.Online + counts.Busy + counts.Away + counts.Offline + counts.OnLeave);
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
