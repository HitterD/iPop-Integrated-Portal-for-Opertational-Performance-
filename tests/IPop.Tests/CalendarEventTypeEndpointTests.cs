using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using static IPop.Api.Endpoints.CalendarEventTypeEndpoints;

namespace IPop.Tests;

/// #206 Admin → Event types over a loopback host (the real endpoint map): everyone signed in reads the enabled types, only Admin
/// writes, every write is audited, built-in types and types in use are never removed, and icons/colours/names are checked.
public class CalendarEventTypeEndpointTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string Base = "/api/admin/calendar/event-types";

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(TestDb t, bool withCalendar = false)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization(o => o.AddPolicy("AdminOnly", p => p.RequireRole("Admin")));
        if (withCalendar)
        {
            b.Services.AddSingleton(NullService.Of<IPop.Application.Realtime.IRealtime>());
            b.Services.AddSingleton(NullService.Of<IPop.Application.Notifications.INotificationGatewayService>());
            b.Services.AddSingleton(NullService.Of<IPop.Application.Rbac.IPermissionEvaluator>());
        }
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        if (withCalendar) app.MapCalendar(); else app.MapCalendarEventTypes();   // MapCalendar maps the event types too
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static HttpRequestMessage Req(HttpMethod m, string path, bool admin = true, object? body = null)
    {
        var r = new HttpRequestMessage(m, path);
        r.Headers.Add("X-Test-Nik", admin ? "ADM-1" : "EMP-1");
        if (admin) r.Headers.Add("X-Test-Admin", "1");
        if (body is not null) r.Content = JsonContent.Create(body);
        return r;
    }

    private static async Task<List<EventTypeDto>> List(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<List<EventTypeDto>>(Web))!;
    }

    private static async Task<string?> Code(HttpResponseMessage r) =>
        (await r.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("code").GetString();

    [Fact]
    public async Task Admin_adds_edits_disables_enables_and_removes_a_type_and_every_step_is_audited()
    {
        using var t = new TestDb();
        var (app, http) = await StartAsync(t);
        await using var _ = app;

        var added = await List(await http.SendAsync(Req(HttpMethod.Post, Base + "/",
            body: new { name = "Training", icon = "graduation-cap", color = "#6A45D6", autoAllDay = true })));
        var training = Assert.Single(added, x => x.Slug == "training");
        Assert.Equal(("Training", "#6a45d6", true, true, false, 5), (training.Name, training.Color, training.CountsAsBusy, training.AutoAllDay, training.IsBuiltIn, training.SortOrder));

        var edited = await List(await http.SendAsync(Req(HttpMethod.Put, $"{Base}/{training.Id}", body: new { name = "Training day", countsAsBusy = false })));
        var e = edited.Single(x => x.Id == training.Id);
        Assert.Equal(("Training day", "training", false, "graduation-cap"), (e.Name, e.Slug, e.CountsAsBusy, e.Icon));

        Assert.False((await List(await http.SendAsync(Req(HttpMethod.Post, $"{Base}/{training.Id}/disable")))).Single(x => x.Id == training.Id).IsEnabled);
        // Disabled types leave the list everyone reads.
        var forUser = await List(await http.SendAsync(Req(HttpMethod.Get, "/api/calendar/event-types", admin: false)));
        Assert.Equal(["cuti", "sakit", "dinas-luar", "wfh"], forUser.Select(x => x.Slug));
        Assert.True((await List(await http.SendAsync(Req(HttpMethod.Post, $"{Base}/{training.Id}/enable")))).Single(x => x.Id == training.Id).IsEnabled);

        var removed = await List(await http.SendAsync(Req(HttpMethod.Delete, $"{Base}/{training.Id}")));
        Assert.DoesNotContain(removed, x => x.Id == training.Id);

        var audit = await t.Verify().AuditLogs.Where(a => a.Entity == "CalendarEventType").OrderBy(a => a.CreatedAt).ToListAsync();
        Assert.Equal(["calendar.event_type.create", "calendar.event_type.update", "calendar.event_type.toggle", "calendar.event_type.toggle", "calendar.event_type.delete"],
            audit.Select(a => a.Action));
        Assert.All(audit, a => { Assert.Equal("ADM-1", a.ActorNik); Assert.Equal(training.Id.ToString(), a.EntityId); });
    }

    [Fact]
    public async Task Built_in_types_and_types_in_use_are_never_removed()
    {
        using var t = new TestDb();
        var me = t.AddUser("EMP-1");
        var (app, http) = await StartAsync(t);
        await using var _ = app;

        var builtIn = await http.SendAsync(Req(HttpMethod.Delete, $"{Base}/{CalendarEventTypes.CutiId}"));
        Assert.Equal(HttpStatusCode.Conflict, builtIn.StatusCode);
        Assert.Equal("built_in", await Code(builtIn));

        var custom = (await List(await http.SendAsync(Req(HttpMethod.Post, Base + "/", body: new { name = "Seminar", icon = "briefcase", color = "#0c8599" }))))
            .Single(x => x.Slug == "seminar");
        var (r, _, _) = await CalendarEndpoints.CreateEventAsync(t.Db, me.Id, new CalendarEndpoints.SaveEventRequest("Seminar", DateTime.UtcNow.Date.AddDays(3),
            DateTime.UtcNow.Date.AddDays(4), AllDay: true, CustomTypeId: custom.Id), default);
        Assert.Equal(CalendarEndpoints.SaveResult.Ok, r);
        var inUse = await http.SendAsync(Req(HttpMethod.Delete, $"{Base}/{custom.Id}"));
        Assert.Equal(HttpStatusCode.Conflict, inUse.StatusCode);
        Assert.Equal("in_use", await Code(inUse));
        Assert.Equal(1, (await List(await http.SendAsync(Req(HttpMethod.Get, Base + "/")))).Single(x => x.Id == custom.Id).EventCount);
        Assert.Equal(5, await t.Verify().CalendarEventTypes.CountAsync());
    }

    [Theory]
    [InlineData("", "palmtree", "#e8590c", "invalid_name")]
    [InlineData("Ok", "skull", "#e8590c", "invalid_icon")]
    [InlineData("Ok", "palmtree", "red", "invalid_color")]
    [InlineData("Ok", "palmtree", "#e8590c;x", "invalid_color")]
    public async Task Bad_names_icons_and_colours_are_refused(string name, string icon, string color, string code)
    {
        using var t = new TestDb();
        var (app, http) = await StartAsync(t);
        await using var _ = app;
        var res = await http.SendAsync(Req(HttpMethod.Post, Base + "/", body: new { name, icon, color }));
        Assert.Equal((HttpStatusCode)422, res.StatusCode);
        Assert.Equal(code, await Code(res));
    }

    [Fact]
    public async Task A_second_type_with_the_same_name_or_key_is_refused()
    {
        using var t = new TestDb();
        var (app, http) = await StartAsync(t);
        await using var _ = app;
        var dup = await http.SendAsync(Req(HttpMethod.Post, Base + "/", body: new { name = "cuti", icon = "plane", color = "#e8590c" }));
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);
        var slug = await http.SendAsync(Req(HttpMethod.Post, Base + "/", body: new { name = "Work from home", slug = "wfh", icon = "home", color = "#2f9e44" }));
        Assert.Equal(HttpStatusCode.Conflict, slug.StatusCode);
        var badSlug = await http.SendAsync(Req(HttpMethod.Post, Base + "/", body: new { name = "Trip", slug = "Trip!", icon = "plane", color = "#2f9e44" }));
        Assert.Equal("invalid_slug", await Code(badSlug));
    }

    [Fact]
    public async Task Only_Admin_writes_and_signed_in_people_read_the_enabled_types()
    {
        using var t = new TestDb();
        var (app, http) = await StartAsync(t);
        await using var _ = app;
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(Req(HttpMethod.Post, Base + "/", admin: false, body: new { name = "X", icon = "car", color = "#636366" }))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(Req(HttpMethod.Get, Base + "/", admin: false))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(Req(HttpMethod.Post, $"{Base}/{CalendarEventTypes.WfhId}/disable", admin: false))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(Req(HttpMethod.Delete, $"{Base}/{CalendarEventTypes.WfhId}", admin: false))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/calendar/event-types")).StatusCode);
        var list = await List(await http.SendAsync(Req(HttpMethod.Get, "/api/calendar/event-types", admin: false)));
        Assert.Equal(4, list.Count);
        Assert.All(list, x => Assert.Null(x.EventCount));
        Assert.Empty(await t.Verify().AuditLogs.Where(a => a.Entity == "CalendarEventType").ToListAsync());
    }

    /// Any interface with every member doing nothing (Task → completed, Task<T> → default, values → default).
    private class NullService : System.Reflection.DispatchProxy
    {
        public static T Of<T>() where T : class => Create<T, NullService>();
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? args)
        {
            var r = m!.ReturnType;
            if (r == typeof(void)) return null;
            if (r == typeof(Task)) return Task.CompletedTask;
            if (r.IsGenericType && r.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var t = r.GetGenericArguments()[0];
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(t).Invoke(null, [t.IsValueType ? Activator.CreateInstance(t) : null]);
            }
            if (r == typeof(ValueTask)) return ValueTask.CompletedTask;
            return r.IsValueType ? Activator.CreateInstance(r) : null;
        }
    }

    // ── PUT /api/calendar/events/{id}: a body without "customTypeId" keeps the type, an explicit null clears it ──

    private static async Task<(Guid Id, string Start, string End)> CutiAsync(TestDb t, Guid owner)
    {
        var start = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(5), DateTimeKind.Utc);
        var (r, ev, _) = await CalendarEndpoints.CreateEventAsync(t.Db, owner, new CalendarEndpoints.SaveEventRequest("Bali", start, start.AddDays(1),
            AllDay: true, CustomTypeId: CalendarEventTypes.CutiId), default);
        Assert.Equal(CalendarEndpoints.SaveResult.Ok, r);
        return (ev!.Id, start.ToString("o"), start.AddDays(1).ToString("o"));
    }

    private static async Task<Guid?> TypeOf(TestDb t, Guid id) =>
        await t.Verify().CalendarEvents.Where(e => e.Id == id).Select(e => e.CustomTypeId).FirstAsync();

    [Fact]
    public async Task Put_without_customTypeId_keeps_Cuti_null_clears_it_and_a_new_id_changes_it()
    {
        using var t = new TestDb();
        var me = t.AddUser("EMP-1");
        var (app, http) = await StartAsync(t, withCalendar: true);
        await using var _ = app;
        var (id, s, e) = await CutiAsync(t, me.Id);

        var omitted = await http.SendAsync(Req(HttpMethod.Put, $"/api/calendar/events/{id}", admin: false, body: new { title = "Bali (moved)", startAt = s, endAt = e, allDay = true }));
        Assert.Equal(HttpStatusCode.OK, omitted.StatusCode);
        Assert.Equal(CalendarEventTypes.CutiId, await TypeOf(t, id));
        Assert.Equal("Bali (moved)", (await t.Verify().CalendarEvents.FirstAsync(x => x.Id == id)).Title);

        var changed = await http.SendAsync(Req(HttpMethod.Put, $"/api/calendar/events/{id}", admin: false,
            body: new { title = "Trip", startAt = s, endAt = e, allDay = true, customTypeId = CalendarEventTypes.DinasLuarId }));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal(CalendarEventTypes.DinasLuarId, await TypeOf(t, id));

        var cleared = await http.SendAsync(Req(HttpMethod.Put, $"/api/calendar/events/{id}", admin: false,
            body: new { title = "Trip", startAt = s, endAt = e, allDay = true, customTypeId = (Guid?)null }));
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.Null(await TypeOf(t, id));
    }

    [Fact]
    public async Task Put_without_customTypeId_still_refuses_people_on_a_typed_event_and_a_hall_room_is_refused_too()
    {
        using var t = new TestDb();
        var me = t.AddUser("EMP-1"); t.AddUser("EMP-2");
        var (app, http) = await StartAsync(t, withCalendar: true);
        await using var _ = app;
        var (id, s, e) = await CutiAsync(t, me.Id);
        var people = await http.SendAsync(Req(HttpMethod.Put, $"/api/calendar/events/{id}", admin: false,
            body: new { title = "Bali", startAt = s, endAt = e, allDay = true, attendeeNiks = new[] { "EMP-2" } }));
        Assert.Equal((HttpStatusCode)422, people.StatusCode);
        Assert.Equal("event_type_personal", await Code(people));
        Assert.Equal(CalendarEventTypes.CutiId, await TypeOf(t, id));

        var start = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(6).AddHours(3), DateTimeKind.Utc);
        var (hall, _, _) = await CalendarEndpoints.CreateEventAsync(t.Db, me.Id, new CalendarEndpoints.SaveEventRequest("Trip", start, start.AddHours(2),
            Location: "SJA Hall · Toraja", CustomTypeId: CalendarEventTypes.DinasLuarId), default);
        Assert.Equal(CalendarEndpoints.SaveResult.EventTypePersonal, hall);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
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
}
