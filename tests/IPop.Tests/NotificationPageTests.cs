using System.Net;
using System.Web;
using Bunit;
using IPop.Api.Endpoints;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Badges;
using IPop.Infrastructure.Notifications;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// /notifications on the group endpoints (stage 2, W1), and what the server adds for it.
public class NotificationPageTests
{
    private sealed class Api : HttpMessageHandler
    {
        public List<FakeRow> Rows { get; } = [];
        public List<string> Calls { get; } = [];
        public List<string> Sent { get; } = [];
        public bool GroupsFail { get; set; }
        /// Answer in pages (size, before, beforeKey), as the server does.
        public bool Paged { get; set; }
        public string[] SavedTags { get; set; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            Calls.Add($"{req.Method.Method} {req.RequestUri.PathAndQuery}");
            if (path == "/api/notifications/v1/groups") return GroupsFail ? new(HttpStatusCode.InternalServerError) : FakeGroups.List(Rows, req.RequestUri, Paged);
            if (path == "/api/notifications/v1/groups/actions")
            {
                var action = await FakeGroups.ReadActionAsync(req, ct);
                Sent.Add(action.Name);
                return FakeGroups.Apply(Rows, action);
            }
            if (path.StartsWith("/api/notifications/v1/groups/"))
            {
                var key = Uri.UnescapeDataString(path["/api/notifications/v1/groups/".Length..]);
                var rows = Rows.Where(r => r.Key == key).OrderByDescending(r => r.At).ToList();
                return FakeGroups.Json(new { key, items = rows.Select(r => r.Latest), total = rows.Count });
            }
            if (path == "/api/notifications/v1/preferences/focus")
            {
                if (req.Method == HttpMethod.Put) Sent.Add(await req.Content!.ReadAsStringAsync(ct));
                return FakeGroups.Json(new { tagFilter = SavedTags });
            }
            if (path == "/api/notifications/v1/preferences") return FakeGroups.Json(new { quietHoursEnabled = false, mutedTypes = "" });
            return new(HttpStatusCode.NotFound);
        }
    }

    private static (BunitContext Ctx, Api Api, ToastService Toasts) Context(params FakeRow[] rows)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        // The "…" menu measures itself before it shows.
        ctx.JSInterop.Setup<double[]>("ipop.measure", _ => true).SetResult([180, 200]);
        ctx.JSInterop.Setup<double>("ipop.viewportWidth").SetResult(1280);
        ctx.JSInterop.Setup<double>("ipop.viewportHeight").SetResult(800);
        var api = new Api();
        api.Rows.AddRange(rows);
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        var toasts = new ToastService();
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(new NotificationState(auth, http, toasts, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(new BadgeState(auth));
        ctx.Services.AddSingleton(new NotificationSettingsState());
        ctx.Services.AddSingleton(new OverlayStack());
        ctx.Services.AddSingleton(new PhoneState(ctx.JSInterop.JSRuntime));
        return (ctx, api, toasts);
    }

    private static readonly Guid Target = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Theory]
    [InlineData("hub.mention", "/hub/{0}", "Mention · The Hub", "Open in The Hub")]
    [InlineData("note.mention", "/notes/{0}", "Mention · Notes", "Open note")]
    [InlineData("project.task_mention", "/projects/{0}?task={0}", "Mention · Projects", "Open task")]
    [InlineData("chat.mention", "/chat/{0}", "Mention · Chat", "Open in Chat")]
    public void A_mention_is_labelled_and_opened_where_it_was_written(string evt, string url, string source, string open)
    {
        var (ctx, _, _) = Context(new FakeRow { EventType = evt, Category = "mention", Title = "Sekar mentioned you", Body = "@you", TargetUrl = string.Format(url, Target) });
        using var _ = ctx;
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => Assert.Equal(source, cut.Find(".notifs-row .nf-src").TextContent));
        cut.WaitForAssertion(() => Assert.Equal(open, cut.Find(".notifs-dt-bar [data-a=open] .lg").TextContent));
    }

    [Theory]
    [InlineData("group", "Chat · Group")]
    [InlineData("dm", "Chat · Direct message")]
    public void The_kind_of_chat_does_not_depend_on_the_text_which_may_be_deleted(string roomType, string source)
    {
        var (ctx, _, _) = Context(new FakeRow
        {
            EventType = "chat.message", Category = "chat", Title = "ICT Team", ActorName = "Budi", Body = "Message deleted",
            TargetUrl = $"/chat/{Target}", RoomType = roomType,
        });
        using var _ = ctx;
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => Assert.Equal(source, cut.Find(".notifs-row .nf-src").TextContent));
    }

    [Fact]
    public void Opening_a_chat_row_reads_the_notification_but_says_the_chat_is_still_unread()
    {
        var (ctx, _, _) = Context(
            new FakeRow { Title = "First", At = DateTime.UtcNow.AddMinutes(-1) },
            new FakeRow { EventType = "chat.message", Category = "chat", Title = "Yoga · 15 new messages", ActorName = "Yoga", Body = "hi", TargetUrl = $"/chat/{Target}", RoomType = "dm", At = DateTime.UtcNow.AddMinutes(-2) });
        using var _ = ctx;
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".notifs-row").Count));
        cut.FindAll(".notifs-row")[1].Click();
        cut.WaitForAssertion(() => Assert.DoesNotContain("unread", cut.FindAll(".notifs-row")[1].ClassList));
        Assert.Contains("15 unread in Chat", cut.Find(".nf-chatn").TextContent);
        Assert.Equal("15 new messages", cut.Find(".notifs-dt-title").TextContent);
    }

    [Fact]
    public void A_list_that_could_not_be_read_says_so_and_never_all_caught_up()
    {
        var (ctx, api, _) = Context(new FakeRow { Title = "Waiting" });
        using var _ = ctx;
        api.GroupsFail = true;
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => Assert.Contains("Couldn’t load your notifications", cut.Find(".notifs-empty[role=alert]").TextContent));
        Assert.Equal("Not up to date", cut.Find(".notifs-list-title small").TextContent);
        Assert.DoesNotContain("All caught up", cut.Markup);

        api.GroupsFail = false;
        cut.Find("[data-a=retry]").Click();
        cut.WaitForAssertion(() => Assert.Equal("Waiting", cut.Find(".notifs-row-title").TextContent));
    }

    [Fact]
    public void Done_takes_the_whole_group_off_and_Undo_brings_it_back()
    {
        var first = new FakeRow { GroupKey = "ticket:1", Category = "tickets", EventType = "ticket.sent", Title = "Printer", At = DateTime.UtcNow.AddMinutes(-9), Needs = "reply" };
        var second = new FakeRow { GroupKey = "ticket:1", Category = "tickets", EventType = "ticket.message_created", Title = "Printer replied", At = DateTime.UtcNow.AddMinutes(-2), Needs = "reply" };
        var (ctx, api, toasts) = Context(first, second, new FakeRow { Title = "Other", At = DateTime.UtcNow.AddMinutes(-20) });
        using var _ = ctx;
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".notifs-row").Count));
        Assert.Contains("2 updates", cut.FindAll(".notifs-row")[0].TextContent);
        Assert.Equal("1", cut.Find(".notifs-nav-item.k-needs .n").TextContent);
        Assert.Equal("2", cut.Find(".notifs-nav-item.k-all .n").TextContent);   // groups, not notifications

        cut.FindAll(".notifs-row")[0].QuerySelector("[data-a=done]")!.Click();
        cut.WaitForAssertion(() => Assert.Equal(["Other"], cut.FindAll(".notifs-row-title").Select(e => e.TextContent)));
        Assert.True(first.IsDone && second.IsDone);
        Assert.False(first.IsRead);   // Done is not read: Undo puts back exactly what was there
        Assert.Empty(cut.FindAll(".notifs-nav-item.k-needs .n"));

        var card = toasts.Active.Single(t => t.Undo != null);
        Assert.Equal("Marked as done", card.Message);
        cut.InvokeAsync(() => toasts.RunUndoAsync(card.Id));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".notifs-row").Count));
        Assert.Equal(["done", "undone"], api.Sent);
    }

    [Fact]
    public void Keyboard_moves_marks_done_and_reads()
    {
        var a = new FakeRow { Title = "A", At = DateTime.UtcNow.AddMinutes(-1) };
        var b = new FakeRow { Title = "B", At = DateTime.UtcNow.AddMinutes(-2) };
        var (ctx, api, _) = Context(a, b);
        using var _ = ctx;
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".notifs-row").Count));
        Assert.False(a.IsRead);   // selected by itself is not read

        cut.FindAll(".notifs-row")[0].KeyDown("j");
        cut.WaitForAssertion(() => Assert.True(b.IsRead));
        cut.FindAll(".notifs-row")[1].KeyDown("u");
        cut.WaitForAssertion(() => Assert.False(b.IsRead));
        cut.FindAll(".notifs-row")[1].KeyDown("e");
        cut.WaitForAssertion(() => Assert.True(b.IsDone));
        Assert.False(a.IsRead);
        Assert.Equal(["read", "unread", "done"], api.Sent);
    }

    [Fact]
    public void A_group_with_news_moves_to_the_top_and_older_pages_still_load()
    {
        var now = DateTime.UtcNow;
        // One page is 50: "Row 50" is the last one loaded, ten older ones are still on the server.
        var rows = Enumerable.Range(1, 60).Select(i => new FakeRow { GroupKey = $"news:{i}", Title = $"Row {i}", At = now.AddMinutes(-i) }).ToArray();
        var (ctx, api, _) = Context(rows);
        using var _ = ctx;
        api.Paged = true;
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => Assert.Equal(50, cut.FindAll(".notifs-row").Count));

        api.Rows.Add(new FakeRow { GroupKey = "news:50", Title = "Row 50 again", At = now });
        cut.InvokeAsync(() => ctx.Services.GetRequiredService<NotificationState>().SetUnread(61));
        cut.WaitForAssertion(() => Assert.Equal(["Row 50 again", "Row 1"], cut.FindAll(".notifs-row-title").Take(2).Select(e => e.TextContent)));
        Assert.Equal(50, cut.FindAll(".notifs-row").Count);

        cut.Find("button.notifs-more").Click();
        cut.WaitForAssertion(() => Assert.Equal(60, cut.FindAll(".notifs-row").Count));
        Assert.Equal("Row 60", cut.FindAll(".notifs-row-title")[^1].TextContent);
    }

    [Fact]
    public void Needs_action_is_its_own_view_and_each_row_says_what_it_waits_for()
    {
        var (ctx, api, _) = Context(
            new FakeRow { Title = "Boiler", Needs = "urgent", Tags = ["urgent"], At = DateTime.UtcNow.AddMinutes(-1) },
            new FakeRow { Title = "Sekar", Category = "mention", EventType = "chat.mention", Needs = "reply", At = DateTime.UtcNow.AddMinutes(-2) },
            new FakeRow { Title = "News", Category = "news", EventType = "news.published", At = DateTime.UtcNow.AddMinutes(-3) });
        using var _ = ctx;
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll(".notifs-row").Count));
        cut.Find(".notifs-nav-item.k-needs").Click();
        cut.WaitForAssertion(() => Assert.Equal(["Needs action", "Mentioned you"], cut.FindAll(".notifs-row .nf-need").Select(e => e.TextContent.Trim())));
        Assert.Equal("Needs action", cut.Find(".notifs-list-title b").TextContent);
        Assert.Contains(api.Calls, c => c.Contains("/groups?view=needs"));
        Assert.DoesNotContain("Needs attention", cut.Markup);
    }

    [Fact]
    public void The_tag_filter_starts_from_the_account_and_is_saved_back()
    {
        var (ctx, api, _) = Context(
            new FakeRow { Title = "Urgent one", Tags = ["urgent"], At = DateTime.UtcNow.AddMinutes(-1) },
            new FakeRow { Title = "Sign one", Tags = ["sign"], At = DateTime.UtcNow.AddMinutes(-2) },
            new FakeRow { Title = "Plain", At = DateTime.UtcNow.AddMinutes(-3) });
        using var _ = ctx;
        api.SavedTags = ["sign"];
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => Assert.Equal(["Sign one"], cut.FindAll(".notifs-row-title").Select(e => e.TextContent)));
        Assert.Equal("true", cut.Find("[data-tag=SIGN]").GetAttribute("aria-pressed"));

        cut.Find("[data-tag=URGENT]").Click();
        cut.WaitForAssertion(() => Assert.Equal(["Urgent one", "Sign one"], cut.FindAll(".notifs-row-title").Select(e => e.TextContent)));
        Assert.Contains(api.Calls, c => HttpUtility.UrlDecode(c).Contains("tag=urgent,sign"));
        Assert.Contains("""{"tagFilter":["urgent","sign"]}""", api.Sent);
    }

    [Fact]
    public void An_urgent_mail_offers_to_stop_treating_its_sender_as_urgent()
    {
        var (ctx, _, _) = Context(new FakeRow { Title = "Dimas Aryasatya", ActorName = "DIMAS ARYASATYA", ActorId = Guid.NewGuid(), Body = "Boiler alarm", Tags = ["urgent"] });
        using var _ = ctx;
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => Assert.Equal("Boiler alarm", cut.Find(".notifs-dt-title").TextContent));   // the subject, not the sender twice
        cut.Find(".notifs-dt-bar [data-a=more]").Click();
        cut.WaitForAssertion(() => Assert.Contains(cut.FindAll(".ctx-item"), i => i.TextContent.Contains("Don’t treat as urgent")));
    }

    [Fact]
    public void A_passcode_is_hidden_in_the_list_and_shown_only_on_request()
    {
        var (ctx, _, _) = Context(new FakeRow { Title = "Yoga", Body = "Meeting passcode: 482913" });
        using var _ = ctx;
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => Assert.Contains("hidden", cut.Find(".notifs-row-body").TextContent));
        Assert.DoesNotContain("482913", cut.Markup);
        cut.Find("[data-a=show]").Click();
        Assert.Contains("482913", cut.Find(".notifs-dt-text").TextContent);
        Assert.DoesNotContain("482913", cut.Find(".notifs-row-body").TextContent);
    }

    [Fact]
    public void The_preview_lists_what_was_folded_into_the_row()
    {
        var (ctx, _, _) = Context(
            new FakeRow { GroupKey = "news:1", Category = "news", EventType = "news.published", Title = "Old", Body = "First version", At = DateTime.UtcNow.AddMinutes(-30), IsRead = true },
            new FakeRow { GroupKey = "news:1", Category = "news", EventType = "news.comment", Title = "New", Body = "A comment", At = DateTime.UtcNow.AddMinutes(-3) });
        using var _ = ctx;
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".nf-hist li").Count));
        Assert.Contains("A comment", cut.FindAll(".nf-hist li")[0].TextContent);
        Assert.Contains("new", cut.FindAll(".nf-hist li")[0].ClassList);
    }

    [Fact]
    public void A_push_to_everybody_is_not_followed_by_everybody_asking_at_once()
    {
        var (ctx, _, _) = Context();
        using var _ = ctx;
        var state = ctx.Services.GetRequiredService<NotificationState>();
        state.OnNotificationReceived(new NotificationDeliveryState(Guid.NewGuid(), Guid.NewGuid(), "delivered", "signalr", 1, DateTime.UtcNow,
            null, null, "News", "For all", "news.published", "normal", "/news", null));
        Assert.InRange(state.ResyncDelay, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3));
        Assert.Equal(1, state.UnreadCount);
    }

    [Fact]
    public void An_undo_card_commits_once_it_goes_away_and_never_after_Undo()
    {
        var toasts = new ToastService();
        var (undone, committed) = (0, 0);
        Guid Show() => toasts.ShowUndo("Deleted", () => { undone++; return Task.CompletedTask; }, commit: () => { committed++; return Task.CompletedTask; });

        var first = Show();
        toasts.RunUndoAsync(first);
        toasts.Dismiss(first);
        Assert.Equal((1, 0), (undone, committed));

        var second = Show();
        toasts.Dismiss(second);
        toasts.RunUndoAsync(second);   // still sliding out: too late
        toasts.Dismiss(second);
        Assert.Equal((1, 1), (undone, committed));

        // Newer cards push the oldest out: it commits then.
        for (var i = 0; i <= ToastService.MaxVisible; i++) Show();
        Assert.Equal(2, committed);
    }

    [Fact]
    public async Task The_bell_counts_groups_and_the_Notifiers_count_stays_per_notification()
    {
        using var t = new TestDb();
        var me = t.AddUser("1");
        var client = t.AddNotificationClient("x", GatewayModules.InternalSecret);
        var room = new ChatRoom { Id = Guid.NewGuid(), Type = "group", Name = "ICT", CreatedAt = DateTime.UtcNow, LastMessageAt = DateTime.UtcNow };
        t.Db.ChatRooms.Add(room);
        void Add(string evt, string url, string body = "b")
        {
            var at = DateTime.UtcNow;
            var r = new NotificationRequest { Id = Guid.NewGuid(), ClientId = client.Id, IdempotencyKey = Guid.NewGuid().ToString("N"), Priority = "normal", EventType = evt, Title = "T", Body = body,
                TargetUrl = url, Status = "delivered", AcceptedAt = at, CreatedAt = at, UpdatedAt = at };
            var d = new NotificationDelivery { Id = Guid.NewGuid(), RequestId = r.Id, UserId = me.Id, Status = "delivered", Channel = "signalr", DeliveredAt = at, CreatedAt = at, UpdatedAt = at };
            NotificationFocus.Stamp(r, d, at);
            t.Db.AddRange(r, d);
        }
        Add("ticket.sent", $"/tickets/{Target}");
        Add("ticket.message_created", $"/tickets/{Target}#messages");
        Add("chat.mention", $"/chat/{room.Id}", "Message deleted");
        await t.Db.SaveChangesAsync();

        var inbox = await NotificationGatewayEndpoints.ListInboxCore(t.Verify(), me.Id, null, null, 1, 20, default);
        Assert.Equal((3, 2), (inbox.UnreadCount, inbox.UnreadGroups));
        Assert.Equal(2, await new NotificationBadgeProvider(t.Verify()).CountAsync(me.Id, default));

        var (_, groups) = await NotificationGatewayEndpoints.ListGroupsCore(t.Verify(), me.Id, null, null, null, null, null, null, null, default);
        Assert.Equal(2, groups!.Counts!.Unread);
        Assert.Equal("group", groups.Items.Single(g => g.Key == $"chat:{room.Id:D}").Latest.RoomType);
        Assert.Null(groups.Items.Single(g => g.Key == $"ticket:{Target:D}").Latest.RoomType);
    }
}
