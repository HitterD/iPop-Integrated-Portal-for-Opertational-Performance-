using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Bunit;
using IPop.Api.Endpoints;
using IPop.Infrastructure.Persistence;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using CalendarPage = IPop.Web.Pages.Calendar;

namespace IPop.Tests;

/// Item 240 — NIK privacy steps B and C for Calendar (office rule 2026-12-17: NIK and position are admin-only; my own NIK
/// is mine to see). Every Calendar, sharing, delegate, meeting and invite-picker reply names people by user id; a
/// non-admin never receives someone else's NIK. Old callers that still send a NIK keep working until their own step C.
[Collection("AvatarPhotos")]
public class CalendarNikStepBcTests : IDisposable
{
    private const string OwnerNik = "S-OWN-11", ViewerNik = "S-VIEW-22", AdminNik = "S-ADM-33", OtherNik = "S-OTH-44";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static DateTime Day(int offset) => DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(offset), DateTimeKind.Utc);

    public void Dispose() => AvatarPhotos.Clear();

    // ── harness ──

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(TestDb t, FakeLiveKit? liveKit = null)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization(o => o.AddPolicy("AdminOnly", p => p.RequireRole("Admin")));
        b.Services.AddSingleton(NullService.Of<IPop.Application.Realtime.IRealtime>());
        b.Services.AddSingleton(NullService.Of<IPop.Application.Notifications.INotificationGatewayService>());
        b.Services.AddSingleton(NullService.Of<IPop.Application.Rbac.IPermissionEvaluator>());
        b.Services.AddSingleton(NullService.Of<IPop.Application.MeetingRooms.IMeetingRecordingService>());
        b.Services.AddSingleton<IPop.Application.Calls.ILiveKitTokenService>(liveKit ?? new FakeLiveKit());
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapCalendar();
        app.MapCalendarSharing();
        app.MapCalendarDelegates();
        app.MapCalendarGroupShares();
        app.MapMeetings();
        app.MapInvitePicker();
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient c, string asNik, HttpMethod m, string path, object? body = null)
    {
        var r = new HttpRequestMessage(m, path);
        r.Headers.Add("X-Test-Nik", asNik);
        if (body is not null) r.Content = JsonContent.Create(body);
        using var res = await c.SendAsync(r);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    private static async Task<string> GetOkAsync(HttpClient c, string asNik, string path)
    {
        var (status, body) = await SendAsync(c, asNik, HttpMethod.Get, path);
        Assert.True(status == HttpStatusCode.OK, $"{path}: {(int)status} {body}");
        return body;
    }

    /// TestDb names a user after the NIK; give everyone a name without it so a NIK in a reply can only come from a NIK field.
    private static IPop.Core.Entities.User Named(IPop.Core.Entities.User u, string name, TestDb t)
    {
        u.Name = name; t.Db.SaveChanges(); return u;
    }

    private static string Window => $"from={Uri.EscapeDataString(Day(0).ToString("o"))}&to={Uri.EscapeDataString(Day(5).ToString("o"))}";

    /// Owner organizes a meeting with the viewer and another colleague, owner and viewer follow each other, each shares with
    /// the other, the viewer manages the owner's calendar. Returns (owner, viewer, other, meeting id, the meeting's event id).
    private static async Task<(IPop.Core.Entities.User Owner, IPop.Core.Entities.User Viewer, IPop.Core.Entities.User Other, Guid MeetingId, Guid EventId)> SeedAsync(TestDb t)
    {
        var owner = Named(t.AddUser(OwnerNik), "Rina Owner", t);
        var viewer = Named(t.AddUser(ViewerNik), "Budi Viewer", t);
        var other = Named(t.AddUser(OtherNik), "Citra Other", t);
        Named(t.AddAdmin(AdminNik), "Ayu Admin", t);
        var start = Day(2).AddHours(3);
        var (r, mid, _) = await MeetingEndpoints.ApplyCreateAsync(t.Db, owner.Id, new MeetingEndpoints.CreateMeetingRequest(
            "Budget review", start, start.AddHours(1), null, null, null, [viewer.Id, other.Id], null, null, null), default);
        Assert.Equal(MeetingEndpoints.CreateResult.Created, r);
        var eventId = await t.Db.CalendarEvents.Where(e => e.MeetingId == mid && e.OwnerId == owner.Id).Select(e => e.Id).FirstAsync();
        Assert.Equal(CalendarSharingEndpoints.AddOtherResult.Added, await CalendarSharingEndpoints.AddOtherAsync(t.Db, viewer.Id, owner.Id.ToString(), default));
        Assert.Equal(CalendarSharingEndpoints.AddOtherResult.Added, await CalendarSharingEndpoints.AddOtherAsync(t.Db, owner.Id, viewer.Id.ToString(), default));
        Assert.Equal(CalendarDelegateEndpoints.GrantResult.Granted,
            await CalendarDelegateEndpoints.GrantAsync(t.Db, null, null, owner.Id, viewer.Id.ToString(), IPop.Core.Entities.DelegateLevel.Edit, owner.Id, default));
        Assert.Equal(CalendarDelegateEndpoints.GrantResult.Granted,
            await CalendarDelegateEndpoints.GrantAsync(t.Db, null, null, viewer.Id, owner.Id.ToString(), IPop.Core.Entities.DelegateLevel.Titles, viewer.Id, default));
        return (owner, viewer, other, mid!.Value, eventId);
    }

    // ── step B: no NIK of anyone else for a non-admin ──

    [Fact]
    public async Task A_non_admin_never_gets_someone_elses_nik_from_any_calendar_meeting_or_picker_endpoint()
    {
        using var t = new TestDb();
        var (owner, viewer, other, mid, eventId) = await SeedAsync(t);
        var (app, c) = await StartAsync(t);
        await using var _ = app;

        var paths = new[]
        {
            "/api/calendar/others", $"/api/calendar/people?userIds={owner.Id}&{Window}", $"/api/calendar/freebusy?userIds={owner.Id},{other.Id}&{Window}",
            "/api/calendar/delegates", "/api/calendar/managed", "/api/calendar/followers", "/api/calendar/all-followers",
            $"/api/calendar/events/{eventId}", $"/api/meetings/{mid}", "/api/meetings/upcoming",
            "/api/invite/suggestions", "/api/invite/search?q=Rina", $"/api/calendar/person/{owner.Id}",
        };
        foreach (var path in paths)
        {
            var body = await GetOkAsync(c, ViewerNik, path);
            Assert.False(body.Contains(OwnerNik) || body.Contains(OtherNik), $"{path} leaked a NIK: {body}");
        }
        var (bs, busy) = await SendAsync(c, ViewerNik, HttpMethod.Post, "/api/invite/busy",
            new { keys = new[] { owner.Id.ToString() }, from = Day(2).AddHours(2), to = Day(2).AddHours(6) });
        Assert.Equal(HttpStatusCode.OK, bs);
        Assert.DoesNotContain(OwnerNik, busy);
        Assert.Equal("busy", JsonDocument.Parse(busy).RootElement[0].GetProperty("state").GetString());

        // The people the replies name are named by user id, so the page still has everything it needs.
        var meeting = JsonSerializer.Deserialize<MeetingEndpoints.MeetingDto>(await GetOkAsync(c, ViewerNik, $"/api/meetings/{mid}"), Web)!;
        Assert.Equal(owner.Id, meeting.OrganizerId);
        Assert.Null(meeting.OrganizerNik);
        Assert.Equal(ViewerNik, meeting.Attendees.Single(a => a.UserId == viewer.Id).Nik);   // my own NIK is mine to see
        Assert.All(meeting.Attendees.Where(a => a.UserId != viewer.Id), a => Assert.Null(a.Nik));
        var detail = JsonSerializer.Deserialize<CalendarEndpoints.CalendarEventDetailDto>(await GetOkAsync(c, ViewerNik, $"/api/calendar/events/{eventId}"), Web)!;
        Assert.Equal(owner.Id, detail.OwnerId);
        Assert.Null(detail.OwnerNik);
        Assert.All(detail.Attendees.Where(a => a.UserId != viewer.Id), a => Assert.Null(a.Nik));
        var delegates = JsonSerializer.Deserialize<List<CalendarDelegateEndpoints.DelegateDto>>(await GetOkAsync(c, ViewerNik, "/api/calendar/delegates"), Web)!;
        Assert.Equal(owner.Id, Assert.Single(delegates).UserId);
        var managed = JsonSerializer.Deserialize<List<CalendarDelegateEndpoints.ManagedCalendarDto>>(await GetOkAsync(c, ViewerNik, "/api/calendar/managed"), Web)!;
        Assert.Equal(owner.Id, Assert.Single(managed).UserId);
        var followers = JsonSerializer.Deserialize<List<CalendarGroupShareEndpoints.FollowerAccessDto>>(await GetOkAsync(c, ViewerNik, "/api/calendar/all-followers"), Web)!;
        Assert.Equal(owner.Id, Assert.Single(followers).UserId);
        var invite = JsonSerializer.Deserialize<InvitePickerEndpoints.InviteSearchDto>(await GetOkAsync(c, ViewerNik, "/api/invite/search?q=Rina"), Web)!;
        Assert.Equal(owner.Id.ToString(), Assert.Single(invite.People).Key);
    }

    [Fact]
    public async Task An_admin_still_gets_niks_where_the_lists_carried_them()
    {
        using var t = new TestDb();
        var (owner, _, _, _, _) = await SeedAsync(t);
        var admin = t.Db.Users.Single(u => u.Nik == AdminNik);
        await CalendarSharingEndpoints.AddOtherAsync(t.Db, admin.Id, OwnerNik, default);
        await CalendarDelegateEndpoints.GrantAsync(t.Db, null, null, admin.Id, OwnerNik, IPop.Core.Entities.DelegateLevel.Titles, admin.Id, default);
        var (app, c) = await StartAsync(t);
        await using var _ = app;

        var others = JsonSerializer.Deserialize<List<CalendarSharingEndpoints.OtherCalendarDto>>(await GetOkAsync(c, AdminNik, "/api/calendar/others"), Web)!;
        Assert.Equal((OwnerNik, owner.Id), (Assert.Single(others).Nik, others[0].UserId));
        var delegates = JsonSerializer.Deserialize<List<CalendarDelegateEndpoints.DelegateDto>>(await GetOkAsync(c, AdminNik, "/api/calendar/delegates"), Web)!;
        Assert.Equal((OwnerNik, owner.Id), (Assert.Single(delegates).Nik, delegates[0].UserId));
        var lanes = JsonSerializer.Deserialize<CalendarSharingEndpoints.FreeBusyDto>(await GetOkAsync(c, AdminNik, $"/api/calendar/freebusy?userIds={owner.Id}&{Window}"), Web)!.Lanes;
        Assert.Equal(OwnerNik, lanes.Single(l => l.UserId == owner.Id).Nik);
    }

    // ── Find a time: ?userIds= for Calendar, ?niks= kept for Directory until its step C ──

    [Fact]
    public async Task Freebusy_takes_user_ids_and_the_old_nik_query_still_echoes_the_callers_key()
    {
        using var t = new TestDb();
        var (owner, viewer, _, _, _) = await SeedAsync(t);
        var (app, c) = await StartAsync(t);
        await using var _ = app;

        var byId = JsonSerializer.Deserialize<CalendarSharingEndpoints.FreeBusyDto>(
            await GetOkAsync(c, ViewerNik, $"/api/calendar/freebusy?userIds={owner.Id}&{Window}&minutes=30"), Web)!;
        var lane = byId.Lanes.Single(l => l.UserId == owner.Id);
        Assert.Null(lane.Nik);
        Assert.Single(lane.Blocks);   // the meeting
        Assert.Equal(ViewerNik, byId.Lanes.Single(l => l.UserId == viewer.Id).Nik);   // "You"

        // EmployeeProfile (Directory) still asks with ?niks={nik} and reads l.Nik: the key it sent comes back.
        var byNik = JsonSerializer.Deserialize<CalendarSharingEndpoints.FreeBusyDto>(
            await GetOkAsync(c, ViewerNik, $"/api/calendar/freebusy?niks={OwnerNik}&{Window}"), Web)!;
        Assert.Equal((OwnerNik, owner.Id), (byNik.Lanes.Single(l => l.UserId == owner.Id).Nik, owner.Id));

        var people = JsonSerializer.Deserialize<List<CalendarSharingEndpoints.PersonBusyItem>>(
            await GetOkAsync(c, ViewerNik, $"/api/calendar/people?userIds={owner.Id}&{Window}"), Web)!;
        Assert.All(people, p => { Assert.Equal(owner.Id, p.UserId); Assert.Null(p.Nik); });
        Assert.NotEmpty(people);
    }

    // ── delegates and owner keys: user id or NIK ──

    [Fact]
    public async Task Delegates_managed_feed_and_on_behalf_writes_take_a_user_id_or_a_nik()
    {
        using var t = new TestDb();
        var (owner, viewer, other, _, _) = await SeedAsync(t);
        var (app, c) = await StartAsync(t);
        await using var _ = app;

        // Grant by id, revoke by NIK (an old caller), grant by NIK, revoke by id.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, ViewerNik, HttpMethod.Put, $"/api/calendar/delegates/{other.Id}", new { level = "titles" })).Status);
        Assert.Contains(JsonSerializer.Deserialize<List<CalendarDelegateEndpoints.DelegateDto>>(await GetOkAsync(c, ViewerNik, "/api/calendar/delegates"), Web)!, d => d.UserId == other.Id);
        var (_, afterNik) = await SendAsync(c, ViewerNik, HttpMethod.Delete, $"/api/calendar/delegates/{OtherNik}");
        Assert.DoesNotContain(JsonSerializer.Deserialize<List<CalendarDelegateEndpoints.DelegateDto>>(afterNik, Web)!, d => d.UserId == other.Id);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, ViewerNik, HttpMethod.Put, $"/api/calendar/delegates/{OtherNik}", new { level = "view" })).Status);
        var (_, afterId) = await SendAsync(c, ViewerNik, HttpMethod.Delete, $"/api/calendar/delegates/{other.Id}");
        Assert.DoesNotContain(JsonSerializer.Deserialize<List<CalendarDelegateEndpoints.DelegateDto>>(afterId, Web)!, d => d.UserId == other.Id);

        // Calendars I manage: the feed by id and by NIK.
        await GetOkAsync(c, ViewerNik, $"/api/calendar/managed/{owner.Id}/feed?{Window}");
        await GetOkAsync(c, ViewerNik, $"/api/calendar/managed/{OwnerNik}/feed?{Window}");

        // A new event on the owner's calendar: ownerId (new) and ownerNik (old) both land there.
        var start = Day(3).AddHours(2);
        foreach (var body in new object[]
        {
            new { title = "By id", startAt = start, endAt = start.AddHours(1), ownerId = owner.Id },
            new { title = "By NIK", startAt = start, endAt = start.AddHours(1), ownerNik = OwnerNik },
        })
            Assert.True((await SendAsync(c, ViewerNik, HttpMethod.Post, "/api/calendar/events", body)).Status is HttpStatusCode.OK or HttpStatusCode.Created);
        Assert.Equal(2, await t.Verify().CalendarEvents.CountAsync(e => e.OwnerId == owner.Id && (e.Title == "By id" || e.Title == "By NIK")));
        Assert.Equal(0, await t.Verify().CalendarEvents.CountAsync(e => e.OwnerId == viewer.Id && (e.Title == "By id" || e.Title == "By NIK")));
    }

    // ── Compose (Projects hands people over): user ids and old NIKs ──

    [Fact]
    public async Task Meeting_people_are_taken_by_user_id_and_by_nik_from_old_callers()
    {
        using var t = new TestDb();
        var (owner, viewer, other, mid, _) = await SeedAsync(t);
        var extra = Named(t.AddUser("S-EXT-55"), "Dewi Extra", t);
        var start = Day(4).AddHours(2);

        // Calendar form: attendeeIds plus attendeeNiks holding an old NIK and a user id.
        var (r, ev, invited) = await CalendarEndpoints.CreateEventAsync(t.Db, owner.Id, new CalendarEndpoints.SaveEventRequest("Plan", start, start.AddHours(1),
            AttendeeIds: [viewer.Id], AttendeeNiks: [OtherNik, extra.Id.ToString()]), default);
        Assert.Equal(CalendarEndpoints.SaveResult.Ok, r);
        Assert.Equal(new[] { viewer.Id, other.Id, extra.Id }.OrderBy(x => x), invited.OrderBy(x => x));

        // Meeting edit (booking sheet / Calls send their picker keys in attendeeNiks): user ids replace the list.
        var upd = new MeetingEndpoints.UpdateMeetingRequest("Budget review", Day(2).AddHours(3), Day(2).AddHours(4), null, null, null,
            [extra.Id.ToString(), OtherNik], null);
        var (ur, _, _) = await MeetingEndpoints.ApplyUpdateAsync(t.Db, mid, owner.Id, upd, default);
        Assert.Equal(MeetingEndpoints.UpdateResult.Applied, ur);
        var people = await t.Verify().MeetingAttendees.Where(a => a.MeetingId == mid).Select(a => a.UserId).ToListAsync();
        Assert.Equal(new[] { owner.Id, other.Id, extra.Id }.OrderBy(x => x), people.OrderBy(x => x));
        Assert.True(ev is not null);
    }

    // ── RSVP on behalf: the NIKs follow the delegate's role, not the (admin) owner's ──

    [Fact]
    public async Task A_non_admin_full_delegate_answering_for_an_admin_gets_no_one_elses_nik()
    {
        using var t = new TestDb();
        var (owner, viewer, other, _, _) = await SeedAsync(t);
        var admin = t.Db.Users.Single(u => u.Nik == AdminNik);
        var start = Day(3).AddHours(5);
        var (r, mid, _) = await MeetingEndpoints.ApplyCreateAsync(t.Db, owner.Id, new MeetingEndpoints.CreateMeetingRequest(
            "Board sync", start, start.AddHours(1), null, null, null, [admin.Id, other.Id], null, null, null), default);
        Assert.Equal(MeetingEndpoints.CreateResult.Created, r);
        Assert.Equal(CalendarDelegateEndpoints.GrantResult.Granted,
            await CalendarDelegateEndpoints.GrantAsync(t.Db, null, null, admin.Id, viewer.Id.ToString(), IPop.Core.Entities.DelegateLevel.Full, admin.Id, default));
        var (app, c) = await StartAsync(t);
        await using var _ = app;

        foreach (var onBehalfOf in new[] { admin.Id.ToString(), AdminNik })
        {
            var (status, body) = await SendAsync(c, ViewerNik, HttpMethod.Post, $"/api/meetings/{mid}/rsvp", new { response = "accept", onBehalfOf });
            Assert.True(status == HttpStatusCode.OK, $"{(int)status} {body}");
            Assert.False(body.Contains(OwnerNik) || body.Contains(OtherNik) || body.Contains(AdminNik), $"RSVP on behalf leaked a NIK: {body}");
            var dto = JsonSerializer.Deserialize<MeetingEndpoints.MeetingDto>(body, Web)!;
            Assert.Null(dto.OrganizerNik);
            Assert.All(dto.Attendees, a => Assert.Null(a.Nik));
            Assert.Equal("accept", dto.Attendees.Single(a => a.UserId == admin.Id).RsvpStatus);
        }

        // The admin answering for themselves still sees the NIKs.
        var (_, own) = await SendAsync(c, AdminNik, HttpMethod.Post, $"/api/meetings/{mid}/rsvp", new { response = "maybe" });
        Assert.Equal(OwnerNik, JsonSerializer.Deserialize<MeetingEndpoints.MeetingDto>(own, Web)!.OrganizerNik);
    }

    // ── Calls: a scheduled meeting joins LiveKit as the user id ──

    [Fact]
    public async Task Scheduled_meeting_livekit_identity_is_the_user_id_never_the_nik()
    {
        using var t = new TestDb();
        var (_, viewer, _, mid, _) = await SeedAsync(t);
        var lk = new FakeLiveKit();
        var (join, code) = await MeetingEndpoints.ResolveJoinAsync(t.Db, lk, MeetingEndpoints.RoomNameFor(mid), viewer.Id, default);
        Assert.Null(code);
        Assert.Equal("token", join!.LiveKitToken);
        Assert.Equal((viewer.Id.ToString(), "Budi Viewer"), (lk.Identity, lk.Name));
        Assert.DoesNotContain(ViewerNik, lk.Identity);
    }

    // ── step C: call-sites ──

    private static string WebPath(params string[] parts) => Path.Combine([NotifierLinkTests.RepoRoot(), "src", "IPop.Web", .. parts]);

    private static IEnumerable<string> CalendarSources() =>
        Directory.GetFiles(WebPath("Pages"), "Calendar*.*")
            .Concat(Directory.GetFiles(WebPath("Components", "Calendar"), "*.*", SearchOption.AllDirectories))
            .Concat(Directory.GetFiles(WebPath("Components", "Phone", "Calendar"), "*.*", SearchOption.AllDirectories))
            .Concat(Directory.GetFiles(WebPath("Components", "Meetings"), "*.*", SearchOption.AllDirectories))
            .Append(WebPath("Components", "CalendarSettingsSheet.razor")).Append(WebPath("Components", "CalendarDelegatesEditor.razor"))
            .Where(f => f.EndsWith(".razor") || f.EndsWith(".cs"));

    [Fact]
    public void Calendar_call_sites_name_people_by_user_id()
    {
        foreach (var file in CalendarSources())
        {
            var src = File.ReadAllText(file);
            Assert.False(src.Contains("PersonAvatar Nik="), $"{Path.GetFileName(file)} still keys an avatar by NIK");
            Assert.False(src.Contains("/api/photos/{"), $"{Path.GetFileName(file)} builds a NIK photo URL");
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(src, @"(PLinks|Links)\.(Chat|Mail|Profile|Calendar|Invite)\([^)]*\.Nik\b"),
                $"{Path.GetFileName(file)} links a person by NIK");
            Assert.False(src.Contains("OwnerNik =="), $"{Path.GetFileName(file)} compares people by NIK");
        }
        var share = File.ReadAllText(WebPath("Pages", "Calendar.Sharing.cs"));
        Assert.Contains("/api/calendar/freebusy?userIds=", share);
        Assert.Contains("/api/calendar/people?userIds=", share);
    }

    [Fact]
    public void Followers_avatars_load_the_photo_by_user_id()
    {
        var id = Guid.NewGuid();
        AvatarPhotos.Set(new Uri("http://api.test/"), new Dictionary<string, string> { [id.ToString()] = "p1" });
        using var ctx = new BunitContext();
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddScoped<OverlayStack>();
        var cut = ctx.Render<IPop.Web.Components.Calendar.CalendarIntroCard>(p => p.Add(c => c.Followers,
            new List<CalendarPage.Follower> { new(null, "Rina Owner", "ICT", id) }));
        Assert.Contains("http://api.test/api/photos/p1", cut.Find(".pav").GetAttribute("style"));
        Assert.Equal(AvatarPalette.For(id.ToString()), AvatarPalette.For((Guid?)id));
    }

    [Fact]
    public void Picked_people_are_compared_and_sent_by_user_id()
    {
        var id = Guid.NewGuid();
        var fromPicker = new MemberSearchRow("NIK-OLD", "Rina", null, null, id);
        var fromInvite = CalendarPage.RowFor(new InvitePersonDto(id.ToString(), "Rina", "ICT"));
        Assert.Equal(CalendarPage.KeyOf(fromPicker), CalendarPage.KeyOf(fromInvite));
        Assert.Equal(id, CalendarPage.IdOf(fromInvite));
        Assert.Equal("", fromInvite.Nik);   // the client holds no NIK for them
        Assert.Equal("NIK-ONLY", CalendarPage.KeyOf(new MemberSearchRow("NIK-ONLY", "Old link", null, null)));   // old link: still a NIK
        Assert.Equal(id, new InvitePersonDto(id.ToString(), "Rina", null).UserId);
        Assert.Null(new InvitePersonDto("NIK-OLD", "Rina", null).UserId);
    }

    // ── fakes ──

    private sealed class FakeLiveKit : IPop.Application.Calls.ILiveKitTokenService
    {
        public string? Identity, Name;
        public string GenerateToken(string roomName, string identity, string name, TimeSpan? ttl = null, IReadOnlyList<string>? sources = null, bool canUpdateOwnMetadata = false)
        {
            Identity = identity; Name = name; return "token";
        }
        public string? PublicUrl => "wss://lk.test";
        public string? ServerUrl => "wss://lk.test";
        public string? ServerApiUrl => "https://lk.test";
        public bool IsConfigured => true;
        public string GenerateAdminToken(string? room, TimeSpan? ttl = null, bool record = false) => "svc";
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

    /// Any interface with every member doing nothing (Task → completed, Task&lt;T&gt; → default, values → default).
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
}
