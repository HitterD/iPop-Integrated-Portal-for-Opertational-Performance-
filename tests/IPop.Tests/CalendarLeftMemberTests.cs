using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using IPop.Api.Endpoints;
using IPop.Application.Calendar;
using IPop.Application.Calls;
using IPop.Application.MeetingRooms;
using IPop.Application.Notifications;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Application.Search;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Calendar.External;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Search.Providers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using static IPop.Api.Endpoints.CalendarEndpoints;

namespace IPop.Tests;

/// Owner rule: access taken away means the content is gone too. Someone who left a chat group, or was removed from it, no longer
/// sees the group's events; an invitation sent to that person stays theirs.
public class CalendarLeftMemberTests
{
    private const string Title = "Budget review";
    private static readonly DateTime At = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(2).AddHours(3), DateTimeKind.Utc);

    private sealed record World(TestDb T, User Owner, User Member, ChatRoom Room) : IDisposable
    {
        public async Task<Guid> EventAsync(string title = Title, params User[] invited)
        {
            var (result, ev, _) = await CreateEventAsync(T.Verify(), Owner.Id,
                new SaveEventRequest(title, At, At.AddHours(1), RoomId: Room.Id, AttendeeIds: invited.Select(u => u.Id).ToList()), default);
            Assert.Equal(SaveResult.Ok, result);
            return ev!.Id;
        }

        /// Out of the group the way Chat does it.
        public async Task GoneAsync(bool removed)
        {
            var chat = T.NewChatService();
            var done = removed ? await chat.RemoveMemberAsync(Owner.Id, Room.Id, Member.Id, default) : await chat.LeaveGroupAsync(Member.Id, Room.Id, default);
            Assert.True(done.Success, done.Error);
        }

        public void Dispose() => T.Dispose();
    }

    private static World NewWorld()
    {
        var t = new TestDb();
        var owner = t.AddUser("LM-OWNER"); var member = t.AddUser("LM-MEMBER");
        var room = t.AddRoom("group", "Finance");
        t.AddMember(room.Id, owner.Id, "owner"); t.AddMember(room.Id, member.Id);
        return new World(t, owner, member, room);
    }

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(TestDb t)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        b.Services.AddSingleton(Unused.Of<IRealtime>());
        b.Services.AddSingleton(Unused.Of<IPermissionEvaluator>());
        b.Services.AddSingleton(Unused.Of<IMeetingRecordingService>());
        b.Services.AddSingleton(Unused.Of<ILiveKitTokenService>());
        b.Services.AddSingleton(Unused.Of<INotificationGatewayService>());
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization();
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapMeetings();
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(HttpClient c, User who, string path)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Add("X-Test-Nik", who.Nik);
        using var res = await c.SendAsync(req);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Group_events_close_for_someone_who_left_or_was_removed_and_open_again_when_they_are_back(bool removed)
    {
        using var w = NewWorld();
        await w.EventAsync();
        var (app, c) = await StartAsync(w.T);
        await using var _ = app;
        var path = $"/api/meetings/room/{w.Room.Id}";

        var before = await GetAsync(c, w.Member, path);
        Assert.Equal(HttpStatusCode.OK, before.Status);
        Assert.Contains(Title, before.Body);

        await w.GoneAsync(removed);
        await w.EventAsync("Planned after they left");

        var gone = await GetAsync(c, w.Member, path);
        Assert.Equal(HttpStatusCode.Forbidden, gone.Status);
        Assert.DoesNotContain(Title, gone.Body);
        Assert.Contains(Title, (await GetAsync(c, w.Owner, path)).Body);   // the people still in the group are not affected

        Assert.True((await w.T.NewChatService().AddMemberAsync(w.Owner.Id, w.Room.Id, w.Member.Id, default)).Success);
        var back = await GetAsync(c, w.Member, path);
        Assert.Equal(HttpStatusCode.OK, back.Status);
        Assert.Contains("Planned after they left", back.Body);   // a member sees all of the group's events, as before
    }

    [Fact]
    public async Task An_invitation_sent_to_the_person_stays_visible_after_they_leave()
    {
        using var w = NewWorld();
        await w.GoneAsync(removed: false);
        var id = await w.EventAsync(Title, w.Member);
        var (app, c) = await StartAsync(w.T);
        await using var _ = app;

        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(c, w.Member, $"/api/meetings/room/{w.Room.Id}")).Status);
        Assert.Contains(Title, (await GetAsync(c, w.Member, "/api/meetings/calendar")).Body);
        Assert.Contains(Title, (await GetAsync(c, w.Member, "/api/meetings/upcoming")).Body);
        Assert.Equal(Title, (await LoadDetailAsync(w.T.Verify(), id, w.Member.Id, default))!.Title);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_other_calendar_reads_give_nothing_of_the_group_after_they_are_out(bool removed)
    {
        using var w = NewWorld();
        // The owner shares their own calendar with the group, details included.
        Assert.Equal(CalendarGroupShareEndpoints.SetResult.Ok, await CalendarGroupShareEndpoints.SetAsync(w.T.Verify(), w.Owner.Id,
            new CalendarGroupShareEndpoints.SetGroupShareRequest(null, w.Room.Id, DelegateLevel.View), default));
        var (_, own, _) = await CreateEventAsync(w.T.Verify(), w.Owner.Id, new SaveEventRequest(Title, At, At.AddHours(1)), default);
        Assert.NotNull(await LoadDetailAsync(w.T.Verify(), own!.Id, w.Member.Id, default));
        Assert.Contains(await PeopleAsync(w), b => b.Title == Title);
        Assert.NotEmpty((await SearchAsync(w)).Items);

        await w.GoneAsync(removed);
        var group = await w.EventAsync(Title + " (group)");

        Assert.Null(await LoadDetailAsync(w.T.Verify(), own.Id, w.Member.Id, default));
        Assert.Null(await LoadDetailAsync(w.T.Verify(), group, w.Member.Id, default));
        Assert.All(await PeopleAsync(w), b => Assert.Null(b.Title));   // busy times only, like for everyone
        Assert.Empty((await SearchAsync(w)).Items);
        Assert.Empty(await CalendarFeedService.BuildAsync(w.T.Verify(), w.Member.Id, At.AddDays(-1), At.AddDays(1), CalendarFeedAccess.All, default));
        Assert.Empty(await CalendarIcsWriter.LoadAsync(w.T.Verify(), w.Member.Id, DateTime.UtcNow, default));
        Assert.Equal(InvitePickerEndpoints.ExpandError.Forbidden,
            (await InvitePickerEndpoints.ExpandAsync(w.T.Verify(), w.Member.Id, "chat", w.Room.Id, default)).Error);
    }

    private static Task<List<CalendarSharingEndpoints.PersonBusyItem>> PeopleAsync(World w) =>
        CalendarSharingEndpoints.BuildPeopleAsync(w.T.Verify(), w.Member.Id, [w.Owner.Id], At.AddDays(-1), At.AddDays(1), default);

    private static Task<SearchPage> SearchAsync(World w) =>
        new CalendarSearchProvider(w.T.Verify()).SearchAsync(new SearchQuery(w.Member.Id, "budget", 1, 20), default);

    /// Services the meeting routes ask for but these requests never call.
    private class Unused : System.Reflection.DispatchProxy
    {
        public static T Of<T>() where T : class => Create<T, Unused>();
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? args) => throw new NotSupportedException(m?.Name);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Nik", out var nik)) return Task.FromResult(AuthenticateResult.NoResult());
            var id = new ClaimsIdentity([new Claim("nik", nik.ToString())], "test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(id), "test")));
        }
    }
}
