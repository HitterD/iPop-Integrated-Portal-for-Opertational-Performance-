using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.News;
using IPop.Application.Notes;
using IPop.Application.Notifications;
using IPop.Application.Projects;
using IPop.Application.Rbac;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// PR A6: every other text the Notifier shows (projects, notes, calendar, meetings, news, chat rooms). Real routes, each read as a
/// browser, as the Android app and as the Notifier.
public class OutsideTextTests
{
    private const string Notifier = "iPopNotifier/1.9.0", Browser = "Mozilla/5.0 (Windows NT 10.0)", Android = "Mozilla/5.0 (Linux; Android 15) iPopAndroid/2.4";
    private const string Secret = "Santos2026", Said = "password: Santos2026 untuk tiket 102938";
    private static readonly DateTime At = new(2026, 12, 24, 3, 0, 0, DateTimeKind.Utc);

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    private static async Task<(string Web, string App)> Both(Func<string, Task<string>> get)
    {
        var (web, android, app) = (await get(Browser), await get(Android), await get(Notifier));
        Assert.Contains(Secret, web);
        Assert.Contains(Secret, android);
        Assert.DoesNotContain(Secret, app);
        Assert.Contains("hidden", app);
        Assert.Contains("102938", app);                                                        // the ticket number stays
        Same(Parse(web), Parse(app));
        return (web, app);
    }

    /// Same fields and the same number of rows.
    private static void Same(JsonElement a, JsonElement b)
    {
        if (a.ValueKind == JsonValueKind.Array)
        {
            Assert.Equal(a.GetArrayLength(), b.GetArrayLength());
            foreach (var (x, y) in a.EnumerateArray().Zip(b.EnumerateArray())) Same(x, y);
        }
        else if (a.ValueKind == JsonValueKind.Object) Assert.Equal(a.EnumerateObject().Select(p => p.Name), b.EnumerateObject().Select(p => p.Name));
    }

    /// Every text in the answer without ids and times: digits alone ("4821") also turn up by chance in a Guid or a fraction of a second.
    private static string Texts(string json)
    {
        static IEnumerable<string> All(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Array => e.EnumerateArray().SelectMany(All),
            JsonValueKind.Object => e.EnumerateObject().SelectMany(p => All(p.Value)),
            JsonValueKind.String when !e.TryGetGuid(out _) && !e.TryGetDateTimeOffset(out _) => [e.GetString()!],
            _ => [],
        };
        return string.Join('\n', All(Parse(json)));
    }

    [Fact]
    public void Digits_in_an_id_or_a_time_are_not_a_leak()
    {
        Assert.Equal("PIN: 4821", Texts("""[{"id":"4821a0f1-0000-4821-8000-000000004821","at":"2026-12-23T03:00:00.4821937Z","day":"2026-12-23T03:00:00.4821","n":4821,"rows":[{"tags":"PIN: 4821"}]}]"""));
    }

    // ── Projects: the real service, after which ProjectNikPrivacy still clears NIKs ──

    [Fact]
    public async Task Tasks_subtasks_and_comments_and_the_NIK_rule_still_applies()
    {
        await using var h = await ProjectDHost.StartAsync();
        async Task<ProjectTaskDto> Task(string title, Guid? parent) => (await new Infrastructure.Projects.ProjectService(h.T.Verify()).CreateTaskAsync(h.Owner.Id,
            new CreateTaskRequest(h.P, parent, title, Said, "todo", null, null, null, null, null, "PIN: 4821"), default)).Task!;
        var task = await Task(Said, null);
        await Task("Checklist, " + Said, task.Id);
        h.T.Db.ProjectTaskComments.Add(new ProjectTaskComment { Id = Guid.NewGuid(), TaskId = task.Id, AuthorId = h.Owner.Id, Content = Said, CreatedAt = At });
        h.T.Db.ProjectTaskAssignees.Add(new ProjectTaskAssignee { TaskId = task.Id, UserId = h.Manager.Id, AssignedAt = At });
        h.T.Db.SaveChanges();

        foreach (var path in new[] { $"/api/projects/tasks/{task.Id}", $"/api/projects/{h.P}/tasks?parentId={task.Id}", $"/api/projects/tasks/{task.Id}/comments" })
        {
            var (web, app) = await Both(async agent =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, path);
                req.Headers.Add("X-Test-Nik", h.Member.Nik);
                req.Headers.TryAddWithoutValidation("User-Agent", agent);
                var res = await h.Client.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                return await res.Content.ReadAsStringAsync();
            });
            if (!path.EndsWith("/comments")) Assert.Contains("PIN: 4821", Texts(web));
            Assert.DoesNotContain("4821", Texts(app));
            foreach (var nik in new[] { h.Owner.Nik, h.Manager.Nik }) { Assert.DoesNotContain($"\"{nik}\"", web); Assert.DoesNotContain($"\"{nik}\"", app); }
        }
        Assert.Equal(Said, h.T.Verify().ProjectTasks.Single(x => x.Id == task.Id).Title);
    }

    // ── Notes, calendar, meetings, news ──

    [Fact]
    public async Task Note_threads_hide_the_quote_and_every_comment()
    {
        using var t = new TestDb();
        var me = t.AddUser("ME");
        await using var host = await Host.StartAsync(t);
        var (_, app) = await Both(a => host.Get($"/api/notes/{Guid.NewGuid()}/threads", me, a));
        var thread = Parse(app)[0];
        Assert.StartsWith("password hidden", thread.GetProperty("quote").GetString());
        Assert.All(thread.GetProperty("comments").EnumerateArray(), c => Assert.StartsWith("password hidden", c.GetProperty("body").GetString()));
    }

    [Fact]
    public async Task Meetings_and_events_hide_the_text_and_the_room_password_but_keep_the_link()
    {
        using var t = new TestDb();
        var me = t.AddUser("ME");
        var meeting = new Meeting { Id = Guid.NewGuid(), Title = "Zoom, " + Said, OrganizerId = me.Id, StartAt = At, EndAt = At.AddHours(1), Status = "scheduled", Location = "Lt. 2, " + Said,
            Link = "https://us02web.zoom.us/j/102938?pwd=aB3xY9&uname=x", Agenda = Said, RoomPassword = "483920", CreatedAt = At };
        var ev = new CalendarEvent { Id = Guid.NewGuid(), OwnerId = me.Id, Title = "Zoom, " + Said, StartAt = At, EndAt = At.AddHours(1), Notes = Said, Location = Said, Link = meeting.Link + " Passcode: 483920", CreatedAt = At };
        t.Db.Meetings.Add(meeting); t.Db.CalendarEvents.Add(ev); t.Db.SaveChanges();
        await using var host = await Host.StartAsync(t);
        foreach (var (path, link) in new[] { ($"/api/meetings/{meeting.Id}", meeting.Link), ($"/api/calendar/events/{ev.Id}", meeting.Link + " Passcode hidden") })
        {
            var (web, app) = await Both(a => host.Get(path, me, a));
            Assert.Contains("aB3xY9", web);
            Assert.Equal(link, Parse(app).GetProperty("link").GetString());
            Assert.DoesNotContain("aB3xY9", app.Replace(meeting.Link, ""));
            Assert.Contains("483920", Texts(web));
            Assert.DoesNotContain("483920", Texts(app));
        }
        Assert.Equal("483920", t.Verify().Meetings.Single().RoomPassword);
    }

    [Fact]
    public async Task News_hides_title_article_summary_and_comments_but_not_the_version_or_the_acknowledgement()
    {
        using var t = new TestDb();
        var me = t.AddUser("ME");
        t.Db.NewsPosts.Add(new NewsPost { Id = FakeNews.Post, Type = "memo", Title = "x", Body = "x", Status = "published", AuthorId = me.Id, CreatedAt = At, UpdatedAt = At });
        t.Db.NewsComments.Add(new NewsComment { Id = Guid.NewGuid(), NewsPostId = FakeNews.Post, AuthorId = me.Id, Body = Said, CreatedAt = At });
        t.Db.SaveChanges();
        await using var host = await Host.StartAsync(t);

        var (web, app) = await Both(a => host.Get($"/api/news/{FakeNews.Post}", me, a));
        Assert.Equal("<h2>Akun baru</h2><table><tr><td>Password</td><td> hidden</td></tr></table><p>Tiket 102938</p>", Parse(app).GetProperty("body").GetString());
        foreach (var field in new[] { "contentVersion", "requiresAcknowledgement", "isAcknowledged", "ackCount", "ackTotal", "status", "bodyFormat", "updatedAt" })
            Assert.Equal(Parse(web).GetProperty(field).GetRawText(), Parse(app).GetProperty(field).GetRawText());
        await Both(a => host.Get("/api/news", me, a));
        await Both(a => host.Get($"/api/news/{FakeNews.Post}/discussion", me, a));
    }

    /// The popup's own text for a published or "please acknowledge" memo, and for an approval.
    [Theory]
    [InlineData("memo.published")]
    [InlineData("memo.reminder")]
    [InlineData("approval.requested")]
    public void News_notifications_are_hidden_on_their_way_to_the_Notifier(string type)
    {
        var shown = PasscodeMask.Hide(new NotificationDeliveryState(Guid.NewGuid(), Guid.NewGuid(), "delivered", "signalr", 1, At, null, null, "[Required Reading Reminder] " + Said, Said, type, "high", "/news/1"));
        Assert.DoesNotContain(Secret, shown.Title + shown.Body);
        Assert.Equal((type, "/news/1"), (shown.EventType, shown.TargetUrl));
    }

    [Fact]
    public void Message_deleted_stays_as_it_is() => Assert.Equal("Message deleted", PasscodeMask.Body("Message deleted"));

    /// Whole, passcode included, so "Join now" stays one click (owner, 2026-12-23).
    [Theory]
    [InlineData("https://us02web.zoom.us/j/1?pwd=aB3xY9&tk=1#x")]
    [InlineData("https://ipop.test/calls/j/482193706#p=483920")]
    [InlineData("/calls/j/482193706#p=483920")]
    [InlineData("zoom.us/j/1?pwd=aB3xY9")]
    [InlineData("https://x.safelinks.test/?url=https%3A%2F%2Fzoom.us%2Fj%2F1%3Fpwd%3DaB3xY9%26tk%3D7&data=5")]
    [InlineData("https://meet.google.com/abc-defg-hij?authuser=0")]
    [InlineData(null)]
    public void A_join_link_stays_whole(string? link) => Assert.Equal(link, PasscodeMask.JoinLink(link));

    /// The field takes any text, so people paste the passcode after the address.
    [Theory]
    [InlineData("https://zoom.us/j/1?x=1 Passcode: 123456", "https://zoom.us/j/1?x=1 Passcode hidden")]
    [InlineData("https://zoom.us/j/1?pwd=aB3 (Passcode: aB3xY9)", "https://zoom.us/j/1?pwd=aB3 (Passcode hidden")]
    [InlineData("https://zoom.us/j/1,Passcode:123456", "https://zoom.us/j/1,Passcode hidden")]
    [InlineData("https://zoom.us/j/1\nMeeting ID: 812 3456 7890\nPassword: rahasia", "https://zoom.us/j/1\nMeeting ID: 812 3456 7890\nPassword hidden")]
    [InlineData("Passcode: 123456 https://zoom.us/j/1?tk=2&pwd=aB3", "Passcode hidden https://zoom.us/j/1?tk=2&pwd=aB3")]
    [InlineData("zoom.us/j/1?pwd=aB3 PIN: 4821", "zoom.us/j/1?pwd=aB3 PIN hidden")]
    [InlineData("/calls/j/482193706#p=483920 passcode 483920", "/calls/j/482193706#p=483920 passcode hidden")]
    [InlineData("Passcode: aB3.x/9", "Passcode hidden")]
    [InlineData("Zoom, room 5", "Zoom, room 5")]
    public void Text_around_a_join_link_is_hidden_too(string link, string expected) => Assert.Equal(expected, PasscodeMask.JoinLink(link));

    [Theory]
    [InlineData("https://zoom.us/j/1?pwd=a ")]
    [InlineData("https://zoom.us/j/1,Passcode:123456 ")]
    [InlineData("%3Fpwd%3Da")]
    [InlineData("%2525")]
    [InlineData(",")]
    [InlineData("a.")]
    [InlineData("password: a ")]
    public void Large_link_fields_are_quick(string piece)
    {
        var text = string.Concat(Enumerable.Repeat(piece, 40_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        PasscodeMask.JoinLink(text);
        PasscodeMask.JoinLink("https://x.test/?" + text);
        Assert.True(watch.Elapsed < LoadTest.Limit, $"{piece}: {watch.Elapsed}");
    }

    /// A value cut short with neither a digit nor ":" near it: the quick check before the cut-off rule must let these through.
    [Theory]
    [InlineData("Password is kop…", "Password hidden…")]
    [InlineData("password IS kop...", "password hidden...")]
    [InlineData("Password adalah kopi", "Password hidden")]
    [InlineData("Kata sandi ialah kop…", "Kata sandi hidden…")]
    [InlineData("Password yaitu kop…", "Password hidden…")]
    public void A_cut_value_after_a_word_is_hidden(string text, string expected) => Assert.Equal(expected, PasscodeMask.Body(text));

    [Fact]
    public async Task Chat_room_names_and_descriptions()
    {
        using var w = new ChatNikPrivacyWorld();
        var room = w.T.Db.ChatRooms.Single(r => r.Id == w.Group.Id);
        room.Description = Said; w.T.Db.SaveChanges();
        var (app, http) = await w.StartAsync();
        try
        {
            await Both(async agent =>
            {
                var req = ChatNikPrivacyWorld.Req(HttpMethod.Get, $"/api/chat/rooms/{w.Group.Id}", ChatNikPrivacyWorld.MeNik);
                req.Headers.TryAddWithoutValidation("User-Agent", agent);
                return await (await http.SendAsync(req)).Content.ReadAsStringAsync();
            });
        }
        finally { http.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    /// Same load rule as #230: time in proportion to the text, for whole responses too.
    [Theory]
    [InlineData("<!--")]
    [InlineData("&#1")]
    [InlineData("password: a ")]
    [InlineData("?pwd=")]
    [InlineData("<a \"")]
    [InlineData("&pwd=x")]
    public void Large_repeated_texts_are_quick(string piece)
    {
        var text = string.Concat(Enumerable.Repeat(piece, 40_000)) + "</";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        IPop.Api.Notifications.OutsideNoteFilter.Hide(new NoteThreadDto(Guid.NewGuid(), text, null, At, null, [new(Guid.NewGuid(), null, "x", null, text, At)]));
        PasscodeMask.JoinLink("https://x.test/?" + text);
        Assert.True(watch.Elapsed < LoadTest.Limit, $"{piece}: {watch.Elapsed}");
    }

    // ── harness ──

    private class FakeNews : DispatchProxy
    {
        public static readonly Guid Post = Guid.NewGuid();
        private static readonly NewsDetailDto Detail = new(Post, "memo", Said, "<h2>Akun baru</h2><table><tr><td>Password</td><td>Santos2026</td></tr></table><p>Tiket 102938</p>", "draft", Guid.NewGuid(), "Sari", "", null, null, Said,
            null, At, false, null, true, [], [new(Guid.NewGuid(), Guid.NewGuid(), "Sari", "reject", Said, At)], false, 3, 10, At, At, BodyFormat: "html", ContentVersion: 4);
        private static readonly NewsSummaryDto Row = new(Post, "memo", Said, "published", "Sari", "", null, At, false, null, true, [], false, At, At, Summary: "Akun baru Password Santos2026 Tiket 102938", ContentVersion: 4);
        protected override object? Invoke(MethodInfo? m, object?[]? a) => m!.Name switch
        {
            nameof(INewsService.GetAsync) => Task.FromResult<NewsDetailDto?>(Detail),
            nameof(INewsService.ListAsync) => Task.FromResult(new IPop.Application.News.PagedResult<NewsSummaryDto>([Row], 1, 1, 20)),
            _ => throw new NotSupportedException(m.Name),
        };
    }

    private class FakeNotes : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? m, object?[]? a) => m!.Name == nameof(INoteService.GetThreadsAsync)
            ? Task.FromResult(new NoteResult<IReadOnlyList<NoteThreadDto>>([new(Guid.NewGuid(), Said, null, At, null, [new(Guid.NewGuid(), null, "Sari", null, Said, At), new(Guid.NewGuid(), null, "Budi", null, Said, At)])], null))
            : throw new NotSupportedException(m.Name);
    }

    private class Unused : DispatchProxy { protected override object? Invoke(MethodInfo? m, object?[]? a) => m!.ReturnType == typeof(Task) ? Task.CompletedTask : null; }

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", Request.Headers["X-Sub"].ToString()), new Claim("nik", Request.Headers["X-Nik"].ToString())], "test")), "test")));
    }

    private sealed class Host(WebApplication app, HttpClient http) : IAsyncDisposable
    {
        private static object Proxy(Type service, Type proxy) => typeof(DispatchProxy).GetMethod("Create", 2, Type.EmptyTypes)!.MakeGenericMethod(service, proxy).Invoke(null, null)!;

        public static async Task<Host> StartAsync(TestDb t)
        {
            var b = WebApplication.CreateBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Services.AddScoped(_ => new IPopDbContext(t.Options));
            b.Services.AddSingleton(typeof(INewsService), Proxy(typeof(INewsService), typeof(FakeNews)));
            b.Services.AddSingleton(typeof(INoteService), Proxy(typeof(INoteService), typeof(FakeNotes)));
            b.Services.AddSingleton<IPermissionEvaluator, AllowAll>();
            // Needed only to build the routes that are not called here.
            foreach (var s in new[] { typeof(IPop.Application.Realtime.IRealtime), typeof(INotificationGatewayService), typeof(IPop.Application.MeetingRooms.IMeetingRecordingService),
                typeof(IPop.Application.Calls.ILiveKitTokenService), typeof(IPop.Application.Attachments.IAttachmentStore), typeof(IProjectService), typeof(IPop.Application.Chat.IChatService),
                typeof(IPop.Application.Chat.IChatNotifier), typeof(Microsoft.AspNetCore.SignalR.IHubContext<IPop.Api.Notes.NotesHub>) })
                b.Services.AddSingleton(s, Proxy(s, typeof(Unused)));
            b.Services.AddScoped<IPop.Infrastructure.Links.SafeHttpFetcher>(_ => throw new NotSupportedException());
            b.Services.AddScoped<IPop.Infrastructure.Notes.NoteFilePreviewService>(_ => throw new NotSupportedException());
            b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
            b.Services.AddAuthorization(o => o.AddPolicy("AdminOnly", p => p.RequireRole("Admin")));
            var app = b.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapCalendar();
            app.MapMeetings();
            app.MapNotes();
            app.MapNews();
            await app.StartAsync();
            return new Host(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
        }

        public async Task<string> Get(string path, User user, string agent)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Add("X-Sub", user.Id.ToString()); req.Headers.Add("X-Nik", user.Nik);
            req.Headers.TryAddWithoutValidation("User-Agent", agent);
            var res = await http.SendAsync(req);
            var text = await res.Content.ReadAsStringAsync();
            Assert.True(res.StatusCode == HttpStatusCode.OK, $"{path} {agent}: {(int)res.StatusCode} {text}");
            return text;
        }

        public async ValueTask DisposeAsync() { http.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }
}
