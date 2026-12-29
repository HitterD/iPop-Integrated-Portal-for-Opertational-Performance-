using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Application.News;
using IPop.Application.Projects;
using IPop.Web.Components.Notifications;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The light actions of the /notifications preview: answer an invitation, confirm a memo, complete a task.
public class NotificationQuickActionTests
{
    private static readonly Guid Me = Guid.Parse("aaaaaaaa-1111-0000-0000-000000000001");
    private static readonly Guid Meeting = Guid.Parse("aaaaaaaa-2222-0000-0000-000000000002");
    private static readonly Guid Event = Guid.Parse("aaaaaaaa-3333-0000-0000-000000000003");
    private static readonly Guid Memo = Guid.Parse("aaaaaaaa-4444-0000-0000-000000000004");
    private static readonly Guid Task_ = Guid.Parse("aaaaaaaa-5555-0000-0000-000000000005");

    private sealed class Api : HttpMessageHandler
    {
        public List<string> Sent { get; } = [];
        public List<string> Read { get; } = [];
        public string Answer = "pending", MeetingStatus = "aktif", TaskStatus = "todo", MemoBody = "Warehouses close on 30 December.";
        public bool Acknowledged, MemoHasFile, Gone, MemoHtml, MemoPlain;
        public int MemoVersion = 3;
        public string Location = "Merapi room";
        public string? Kind, VoiceRoom;
        public TimeSpan StartsIn = TimeSpan.FromDays(1);
        /// Status and code the next action is refused with; null = it succeeds.
        public (HttpStatusCode Status, string Code)? Refuse;
        public List<FakeRow> Rows { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/auth/login") return Ok(new { accessToken = "t", refreshToken = "r", accessTokenExpiresAt = DateTime.UtcNow.AddHours(1), mustChangePassword = false });
            if (path == "/api/directory/me") return Ok(new { nik = "U1", name = "Me", userId = Me, roles = Array.Empty<string>() });
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);

            if (path == "/api/notifications/v1/groups") return FakeGroups.List(Rows, req.RequestUri);
            if (path == "/api/notifications/v1/groups/actions")
            {
                Sent.Add($"groups {body}");
                return FakeGroups.Apply(Rows, await FakeGroups.ReadActionAsync(new HttpRequestMessage(HttpMethod.Post, "http://x/") { Content = new StringContent(body) }, ct));
            }
            if (path.StartsWith("/api/notifications/")) return new(HttpStatusCode.NotFound);

            if (req.Method == HttpMethod.Get)
            {
                Read.Add(path);
                if (Gone) return new(HttpStatusCode.NotFound);
                if (path == $"/api/calendar/events/{Event}") return Ok(new { meetingId = Meeting });
                if (path == $"/api/meetings/{Meeting}") return Ok(new
                {
                    id = Meeting, startAt = DateTime.UtcNow + StartsIn, endAt = DateTime.UtcNow + StartsIn + TimeSpan.FromHours(1), location = Location,
                    kind = Kind, roomName = VoiceRoom,
                    organizerName = "LARAS WIDYA", status = MeetingStatus, attendees = new[] { new { userId = Me, rsvpStatus = Answer } },
                    acceptCount = Answer == "accept" ? 5 : 4, declineCount = 0, pendingCount = Answer == "pending" ? 2 : 1, agenda = "Line capacity. Passcode: 482913",
                });
                if (path == $"/api/news/{Memo}") return Ok(new NewsDetailDto(Memo, "memo", "Stock count", MemoBody, "published", Guid.NewGuid(), "Human Capital", "", null, null, null,
                    null, DateTime.UtcNow, false, null, true, [], [], Acknowledged, 0, 1, DateTime.UtcNow, DateTime.UtcNow, DateTime.UtcNow.AddDays(3),
                    BodyFormat: !MemoPlain && (MemoHtml || MemoBody.StartsWith('<')) ? "html" : "plain", Attachments: MemoHasFile ? [new NewsAttachmentDto(Guid.NewGuid(), "plan.pdf", "application/pdf", 10)] : [], ContentVersion: MemoVersion));
                if (path == $"/api/projects/tasks/{Task_}") return Ok(TaskDto());
                return new(HttpStatusCode.NotFound);
            }

            if (!path.StartsWith("/api/meetings/") && !path.StartsWith("/api/news/") && !path.StartsWith("/api/projects/")) return Ok(new { });
            Sent.Add($"{path}{req.RequestUri.Query} {body}".TrimEnd());
            if (Refuse is { } no) return new(no.Status) { Content = JsonContent.Create(new { code = no.Code }) };
            if (path.EndsWith("/rsvp")) Answer = body.Contains("accept") ? "accept" : "decline";
            if (path.EndsWith("/acknowledge")) Acknowledged = true;
            if (path.EndsWith("/move")) { TaskStatus = body.Contains("\"done\"") ? "done" : "todo"; return Ok(TaskDto()); }
            return Ok(new { });
        }

        private ProjectTaskDto TaskDto() => new(Task_, Guid.NewGuid(), null, "Update the checklist", "Add the two new fillers.", TaskStatus, "high", null, DateTime.Today,
            null, null, 0, null, false, null, false, null, Guid.NewGuid(), "Bima", [], 4, 3, DateTime.UtcNow, DateTime.UtcNow);

        private static HttpResponseMessage Ok(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }

    private static async Task<(BunitContext Ctx, ToastService Toasts)> Context(Api api)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        await auth.LoginAsync("U1", "pw", null);
        await auth.LoadMeAsync();
        var toasts = new ToastService();
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(new NotificationState(auth, http, toasts, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(new BadgeState(auth));
        ctx.Services.AddSingleton(new NotificationSettingsState());
        ctx.Services.AddSingleton(new OverlayStack());
        ctx.Services.AddSingleton(new PhoneState(ctx.JSInterop.JSRuntime));
        return (ctx, toasts);
    }

    private static IRenderedComponent<NotificationQuickAction> Render(BunitContext ctx, QuickKind kind, Guid id)
    {
        var cut = ctx.Render<NotificationQuickAction>(p => p.Add(x => x.Target, new QuickTarget(kind, id)).Add(x => x.Excerpt, "excerpt").Add(x => x.Chosen, true));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[role=status][aria-label=Loading]")));
        return cut;
    }

    [Theory]
    [InlineData("meeting.invited", "/calls?tab=scheduled&meeting=aaaaaaaa-2222-0000-0000-000000000002", "rsvp", "meeting", QuickKind.Meeting)]
    [InlineData("meeting.invited", "/calendar?event=aaaaaaaa-3333-0000-0000-000000000003&date=2026-12-25", null, "meeting", QuickKind.CalendarEvent)]
    [InlineData("mail.new", "/mail?mailId=aaaaaaaa-4444-0000-0000-000000000004", "rsvp", "mail", QuickKind.MailInvite)]
    [InlineData("memo.mandatory", "/news/aaaaaaaa-4444-0000-0000-000000000004", "ack", "news", QuickKind.Memo)]
    [InlineData("project.task_due_today", "/projects/aaaaaaaa-1111-0000-0000-000000000001?task=aaaaaaaa-5555-0000-0000-000000000005", "task", "task", QuickKind.Task)]
    public void Each_kind_of_row_gets_its_action(string evt, string url, string? need, string category, QuickKind kind) =>
        Assert.Equal(kind, QuickTarget.Of(evt, url, need, category)!.Kind);

    [Theory]
    [InlineData("mail.new", "/mail?mailId=aaaaaaaa-4444-0000-0000-000000000004", "urgent", "mail")]
    [InlineData("news.published", "/news/aaaaaaaa-4444-0000-0000-000000000004", null, "news")]
    [InlineData("chat.mention", "/chat/aaaaaaaa-4444-0000-0000-000000000004", "reply", "mention")]
    [InlineData("project.task_mention", "/projects/aaaaaaaa-1111-0000-0000-000000000001?task=aaaaaaaa-5555-0000-0000-000000000005", "reply", "mention")]
    public void Other_rows_get_none(string evt, string url, string? need, string category) => Assert.Null(QuickTarget.Of(evt, url, need, category));

    [Theory]
    [InlineData(QuickKind.Meeting, "accept", "You accepted this invitation.")]
    [InlineData(QuickKind.CalendarEvent, "decline", "You declined this invitation.")]
    public async Task An_invitation_is_answered_through_Meetings(QuickKind kind, string what, string after)
    {
        var api = new Api();
        var (ctx, toasts) = await Context(api);
        using var _ = ctx;
        var cut = Render(ctx, kind, kind == QuickKind.Meeting ? Meeting : Event);
        Assert.Contains("Merapi room", cut.Markup);
        Assert.Contains("4 accepted, 2 waiting", cut.Markup);
        Assert.DoesNotContain("482913", cut.Markup);

        cut.Find($"[data-a={what}]").Click();
        cut.WaitForAssertion(() => Assert.Contains(after, cut.Find(".nf-state").TextContent));
        Assert.Equal([$"/api/meetings/{Meeting}/rsvp {{\"response\":\"{what}\"}}"], api.Sent);
        Assert.Empty(cut.FindAll("[data-a=accept]"));
        Assert.Contains(toasts.Active, t => t.Message.StartsWith("Invitation"));
    }

    [Theory]
    [InlineData("room", "SJA Hall · Kalosi", null, "/calls?tab=scheduled&meeting={id}&join=1", "Join meeting")]
    [InlineData("voice", "Online · iPop Meeting", "meeting-1", "/meet/meeting-1", "Join call")]
    public async Task Join_is_there_before_and_after_the_invitation_is_accepted(string kind, string location, string? voiceRoom, string href, string label)
    {
        href = href.Replace("{id}", Meeting.ToString());
        var api = new Api { Kind = kind, Location = location, VoiceRoom = voiceRoom, StartsIn = TimeSpan.FromMinutes(-5) };
        var (ctx, _) = await Context(api);
        using var __ = ctx;
        var cut = Render(ctx, QuickKind.Meeting, Meeting);
        Assert.Equal((href, label), (cut.Find("a[data-a=join]").GetAttribute("href"), cut.Find("a[data-a=join]").TextContent.Trim()));
        Assert.Contains("nf-soft", cut.Find("[data-a=join]").ClassName);   // Accept is the first choice while unanswered

        cut.Find("[data-a=accept]").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-a=accept]")));
        Assert.Equal(href, cut.Find("a[data-a=join]").GetAttribute("href"));
        Assert.Contains("nf-primary", cut.Find("[data-a=join]").ClassName);
    }

    [Fact]
    public async Task Join_stays_after_declining_because_they_may_still_walk_in()
    {
        var (ctx, _) = await Context(new Api { Kind = "room", Location = "SJA Hall · Kalosi", Answer = "decline", StartsIn = TimeSpan.FromMinutes(-5) });
        using var __ = ctx;
        Assert.Equal($"/calls?tab=scheduled&meeting={Meeting}&join=1", Render(ctx, QuickKind.Meeting, Meeting).Find("a[data-a=join]").GetAttribute("href"));
    }

    [Fact]
    public async Task Join_waits_until_ten_minutes_before_the_start()
    {
        var (ctx, _) = await Context(new Api { Kind = "room", Location = "SJA Hall · Kalosi", Answer = "accept" });
        using var __ = ctx;
        var join = Render(ctx, QuickKind.Meeting, Meeting).Find("[data-a=join]");
        Assert.True(join.HasAttribute("disabled"));
        Assert.False(join.HasAttribute("href"));
        Assert.StartsWith("Join opens at ", join.TextContent.Trim());
    }

    [Fact]
    public async Task Join_opens_while_the_preview_stays_on_screen()
    {
        var (ctx, _) = await Context(new Api { Kind = "room", Location = "SJA Hall · Kalosi", Answer = "accept", StartsIn = CallsSchedule.JoinLead + TimeSpan.FromSeconds(3) });
        using var __ = ctx;
        var cut = Render(ctx, QuickKind.Meeting, Meeting);
        Assert.Empty(cut.FindAll("a[data-a=join]"));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("a[data-a=join]")), TimeSpan.FromSeconds(15));
    }

    [Theory]
    [InlineData("accept", "dibatalkan", -5)]
    [InlineData("accept", "aktif", -90)]   // over
    public async Task No_Join_once_cancelled_or_over(string answer, string status, int startsInMinutes)
    {
        var (ctx, _) = await Context(new Api { Kind = "room", Location = "SJA Hall · Kalosi", Answer = answer, MeetingStatus = status, StartsIn = TimeSpan.FromMinutes(startsInMinutes) });
        using var __ = ctx;
        Assert.Empty(Render(ctx, QuickKind.Meeting, Meeting).FindAll("[data-a=join]"));
    }

    [Fact]
    public async Task A_refused_answer_is_shown_as_a_failure_and_nothing_claims_success()
    {
        var api = new Api { Refuse = (HttpStatusCode.Forbidden, "not_invited") };
        var (ctx, toasts) = await Context(api);
        using var _ = ctx;
        var cut = Render(ctx, QuickKind.Meeting, Meeting);
        cut.Find("[data-a=accept]").Click();
        cut.WaitForAssertion(() => Assert.Contains("no longer invited", cut.Find("[role=alert]").TextContent));
        Assert.Single(cut.FindAll("[data-a=accept]"));
        Assert.DoesNotContain("You accepted", cut.Markup);
        Assert.Empty(toasts.Active);
    }

    [Fact]
    public async Task A_cancelled_meeting_offers_no_answer()
    {
        var (ctx, _) = await Context(new Api { MeetingStatus = "dibatalkan" });
        using var _c = ctx;
        var cut = Render(ctx, QuickKind.Meeting, Meeting);
        Assert.Contains("This meeting was cancelled.", cut.Markup);
        Assert.Empty(cut.FindAll("[data-a=accept]"));
    }

    [Fact]
    public async Task A_memo_that_is_all_text_is_confirmed_for_the_version_shown()
    {
        var api = new Api();
        var (ctx, _) = await Context(api);
        using var _c = ctx;
        var cut = Render(ctx, QuickKind.Memo, Memo);
        Assert.Contains("Warehouses close on 30 December.", cut.Find(".notifs-dt-text").TextContent);
        cut.Find("[data-a=confirm]").Click();
        cut.WaitForAssertion(() => Assert.Contains("You confirmed this memo.", cut.Markup));
        Assert.Equal([$"/api/news/{Memo}/acknowledge?contentVersion=3"], api.Sent);
    }

    [Theory]
    [InlineData(true, "Warehouses close.")]
    [InlineData(false, "<p>Read the plan</p><img src=\"x.png\">")]
    [InlineData(false, "<p>Fill in <a href=\"https://example.invalid/form\">the form</a> today.</p>")]
    public async Task A_memo_with_more_than_text_is_not_confirmed_from_here(bool file, string body)
    {
        var api = new Api { MemoHasFile = file, MemoBody = body };
        var (ctx, _) = await Context(api);
        using var _c = ctx;
        var cut = Render(ctx, QuickKind.Memo, Memo);
        Assert.Empty(cut.FindAll("[data-a=confirm]"));
        if (file) Assert.Contains("Open it to read everything", cut.Markup);
    }

    /// A memo made through the API: markup in a body that is not marked as HTML.
    [Theory]
    [InlineData("<p>Dear all,</p><p>a &lt; b, pass<b>code</b>: 482913</p>", "Dear all,\na < b, passcode hidden", true)]
    [InlineData("<p>Read <a href=\"https://example.invalid/\">this</a></p>", "Read this", false)]
    [InlineData("Fill in <nama>, a < b", "Fill in <nama>, a < b", true)]
    public async Task A_plain_memo_with_markup_reads_as_text(string body, string shown, bool confirm)
    {
        var api = new Api { MemoPlain = true, MemoBody = body };
        var (ctx, _) = await Context(api);
        using var _c = ctx;
        var cut = Render(ctx, QuickKind.Memo, Memo);
        Assert.Equal(shown, cut.Find(".notifs-dt-text").TextContent);
        Assert.Equal(confirm ? 1 : 0, cut.FindAll("[data-a=confirm]").Count);
    }

    [Fact]
    public async Task A_long_memo_is_shown_to_its_last_word_before_it_can_be_confirmed()
    {
        var api = new Api { MemoBody = "<p>" + string.Concat(Enumerable.Repeat("Count every pallet in the warehouse. ", 200)) + "</p><p>The last word is Friday.</p>" };
        var (ctx, _) = await Context(api);
        using var _c = ctx;
        var cut = Render(ctx, QuickKind.Memo, Memo);
        Assert.Contains("The last word is Friday.", cut.Find(".notifs-dt-text").TextContent);
        Assert.Single(cut.FindAll("[data-a=confirm]"));
    }

    [Fact]
    public async Task A_memo_longer_than_the_preview_reads_is_not_confirmed_from_here()
    {
        var api = new Api { MemoBody = "<p>" + new string('a', 100_001) + "</p>" };
        var (ctx, _) = await Context(api);
        using var _c = ctx;
        var cut = Render(ctx, QuickKind.Memo, Memo);
        Assert.Empty(cut.FindAll("[data-a=confirm]"));
    }

    [Fact]
    public async Task A_memo_selected_for_the_person_is_not_fetched_until_they_ask()
    {
        var api = new Api();
        api.Rows.Add(new FakeRow { GroupKey = $"news:{Memo}", Category = "news", EventType = "memo.mandatory", Title = "Stock count", Body = "Warehouses close.",
            Needs = "ack", TargetUrl = $"/news/{Memo}" });
        var (ctx, _) = await Context(api);
        using var _c = ctx;
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => cut.Find("[data-a=read-memo]"));
        Assert.DoesNotContain(api.Read, p => p.StartsWith("/api/news/"));
        Assert.Empty(cut.FindAll("[data-a=confirm]"));

        cut.FindAll(".notifs-row")[0].Click();   // the person opens the row themselves
        cut.WaitForAssertion(() => cut.Find("[data-a=confirm]"));
        Assert.Single(api.Read, p => p.StartsWith("/api/news/"));
    }

    [Fact]
    public async Task A_memo_that_changed_meanwhile_is_not_confirmed()
    {
        var api = new Api { Refuse = (HttpStatusCode.Conflict, "post_content_conflict") };
        var (ctx, toasts) = await Context(api);
        using var _c = ctx;
        var cut = Render(ctx, QuickKind.Memo, Memo);
        cut.Find("[data-a=confirm]").Click();
        cut.WaitForAssertion(() => Assert.Contains("The memo changed", cut.Find("[role=alert]").TextContent));
        Assert.DoesNotContain("You confirmed", cut.Markup);
        Assert.Empty(toasts.Active);
    }

    [Fact]
    public async Task A_task_is_completed_through_Projects_and_Undo_reopens_it()
    {
        var api = new Api();
        var (ctx, toasts) = await Context(api);
        using var _c = ctx;
        var cut = Render(ctx, QuickKind.Task, Task_);
        Assert.Contains("3 of 4 done", cut.Markup);
        Assert.Contains("To do", cut.Find(".notifs-info").TextContent);
        cut.Find("[data-a=complete]").Click();
        cut.WaitForAssertion(() => Assert.Contains("This task is complete.", cut.Markup));
        var card = toasts.Active.Single(t => t.Undo != null);
        Assert.Equal("Task completed", card.Message);
        await cut.InvokeAsync(() => toasts.RunUndoAsync(card.Id));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("[data-a=complete]")));
        Assert.Equal([$"/api/projects/tasks/{Task_}/move {{\"status\":\"done\"}}", $"/api/projects/tasks/{Task_}/move {{\"status\":\"todo\",\"statusOptionId\":null}}"], api.Sent);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, "unmet_dependencies", "waits for other tasks")]
    [InlineData(HttpStatusCode.Forbidden, "", "can't complete this task")]
    public async Task A_task_that_cannot_be_completed_says_why(HttpStatusCode status, string code, string said)
    {
        var api = new Api { Refuse = (status, code) };
        var (ctx, _) = await Context(api);
        using var _c = ctx;
        var cut = Render(ctx, QuickKind.Task, Task_);
        cut.Find("[data-a=complete]").Click();
        cut.WaitForAssertion(() => Assert.Contains(said, cut.Find("[role=alert]").TextContent));
        Assert.Single(cut.FindAll("[data-a=complete]"));
    }

    [Fact]
    public async Task A_task_under_way_reads_In_progress()
    {
        var (ctx, _) = await Context(new Api { TaskStatus = "doing" });
        using var _c = ctx;
        Assert.Contains("In progress", Render(ctx, QuickKind.Task, Task_).Find(".notifs-info").TextContent);
    }

    [Fact]
    public async Task Something_that_is_gone_says_so()
    {
        var (ctx, _) = await Context(new Api { Gone = true });
        using var _c = ctx;
        var cut = Render(ctx, QuickKind.Task, Task_);
        Assert.Contains("This task is no longer available to you.", cut.Markup);
        Assert.Empty(cut.FindAll("button"));
    }

    [Fact]
    public async Task The_preview_of_a_due_task_offers_the_action_and_marks_nothing_Done_itself()
    {
        var api = new Api();
        api.Rows.Add(new FakeRow { GroupKey = $"task:{Task_}", Category = "task", EventType = "project.task_due_today", Title = "Task due today", Body = "Update the checklist",
            Needs = "task", TargetUrl = $"/projects/{Guid.NewGuid()}?task={Task_}" });
        var (ctx, _) = await Context(api);
        using var _c = ctx;
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => cut.Find("[data-a=complete]").Click());
        cut.WaitForAssertion(() => Assert.Contains("This task is complete.", cut.Markup));
        Assert.DoesNotContain(api.Sent, s => s.Contains("\"done\"") && s.StartsWith("groups"));   // Projects closes what waited
        Assert.Single(cut.FindAll(".notifs-row"));
    }
}
