using System.Net;
using Bunit;
using IPop.Web.Layout;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The bell popover (W3): the page's rows, masked before they are kept, and the same numbers.
public class NotificationBellTests
{
    private static readonly Guid Room = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");

    private sealed class Api : HttpMessageHandler
    {
        public List<FakeRow> Rows { get; } = [];
        public List<string> Calls { get; } = [];
        public List<string> Sent { get; } = [];
        public bool Fail { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            Calls.Add($"{req.Method.Method} {req.RequestUri.PathAndQuery}");
            // Signed in, the bell re-reads its number and says so: the popover must not load its list twice for it.
            if (path == "/api/auth/login") return Json(new { accessToken = "t", refreshToken = "r", accessTokenExpiresAt = DateTime.UtcNow.AddHours(1), mustChangePassword = false });
            if (path == "/api/notifications/v1/inbox") return Json(new { items = Array.Empty<object>(), totalCount = 0, unreadCount = Rows.Count(r => !r.IsRead), page = 1, pageSize = 6 });
            if (path == "/api/notifications/v1/groups") return Fail ? new(HttpStatusCode.InternalServerError) : FakeGroups.List(Rows, req.RequestUri, paged: true);
            if (path == "/api/notifications/v1/groups/actions")
            {
                var action = await FakeGroups.ReadActionAsync(req, ct);
                Sent.Add($"{action.Name} {string.Join(',', action.Keys)}");
                return FakeGroups.Apply(Rows, action);
            }
            return new(HttpStatusCode.NotFound);
        }
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(value) };

    private sealed record Bell(BunitContext Ctx, Api Api, ToastService Toasts, IRenderedComponent<BellPopover> Cut, List<string> Closed) : IDisposable
    {
        public void Dispose() => Ctx.Dispose();
        public string Path => new Uri(Ctx.Services.GetRequiredService<NavigationManager>().Uri).PathAndQuery;
    }

    private static Bell Open(bool open = true, int unread = 2, params FakeRow[] rows) => Open(open, unread, signedIn: false, rows);

    private static Bell Open(bool open, int unread, bool signedIn, FakeRow[] rows)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var api = new Api();
        api.Rows.AddRange(rows);
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        if (signedIn) auth.LoginAsync("U1", "pw", null).GetAwaiter().GetResult();   // the fake answers at once
        var toasts = new ToastService();
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(new NotificationState(auth, http, toasts, ctx.JSInterop.JSRuntime));
        var closed = new List<string>();
        var cut = ctx.Render<BellPopover>(p => p.Add(x => x.Open, open).Add(x => x.Unread, unread).Add(x => x.OnClose, () => closed.Add("closed")));
        return new(ctx, api, toasts, cut, closed);
    }

    private static FakeRow Chat() => new()
    {
        GroupKey = $"chat:{Room}", Category = "chat", EventType = "chat.message", Title = "Yoga · 15 new messages", ActorName = "Yoga",
        Body = "Meeting passcode: 482913", TargetUrl = $"/chat/{Room}", At = DateTime.UtcNow.AddMinutes(-2),
    };

    private static FakeRow[] Ticket() =>
    [
        new() { GroupKey = "ticket:1", Category = "tickets", EventType = "ticket.sent", Title = "Printer", Body = "Sent", TargetUrl = "/tickets/1", At = DateTime.UtcNow.AddMinutes(-60) },
        new() { GroupKey = "ticket:1", Category = "tickets", EventType = "ticket.message_created", Title = "Printer password: Santos2026", Body = "Nadia replied", TargetUrl = "/tickets/1", At = DateTime.UtcNow.AddMinutes(-5), Tags = ["urgent"] },
    ];

    [Fact]
    public void One_row_per_thing_with_passcodes_hidden_and_the_bells_number()
    {
        using var bell = Open(true, 2, [Chat(), .. Ticket()]);
        bell.Cut.WaitForAssertion(() => Assert.Equal(2, bell.Cut.FindAll(".apple-notif-row").Count));
        var markup = bell.Cut.Markup;
        Assert.DoesNotContain("482913", markup);
        Assert.DoesNotContain("Santos2026", markup);
        var rows = bell.Cut.FindAll(".apple-notif-row");
        Assert.All(rows, r => Assert.Contains("hidden", r.TextContent));
        Assert.Contains("15 new", rows[0].TextContent);
        Assert.Equal("Yoga", rows[0].QuerySelector(".apple-notif-row-title")!.TextContent);
        Assert.Contains("iDesk", rows[1].QuerySelector(".apple-notif-mod")!.TextContent);
        Assert.Contains("2 updates", rows[1].TextContent);
        Assert.Equal("URGENT", rows[1].QuerySelector(".mtag")!.TextContent);
        Assert.Equal("2 new", bell.Cut.Find(".apple-notif-unread-badge").TextContent);
        Assert.Equal("2", bell.Cut.Find(".bell-btn .badge").TextContent);
        Assert.Contains(bell.Api.Calls, c => c.Contains("/groups?view=all&size=6"));
    }

    [Fact]
    public void Closed_it_asks_for_nothing()
    {
        using var bell = Open(open: false, unread: 3, rows: [Chat()]);
        Assert.Empty(bell.Api.Calls);
        Assert.Equal("3", bell.Cut.Find(".bell-btn .badge").TextContent);
        Assert.Equal("false", bell.Cut.Find(".bell-btn").GetAttribute("aria-expanded"));
    }

    [Fact]
    public void A_click_reads_the_group_and_goes_straight_to_it()
    {
        using var bell = Open(true, 1, [Chat()]);
        bell.Cut.WaitForAssertion(() => bell.Cut.Find(".apple-notif-row"));
        bell.Cut.Find(".apple-notif-row").Click();
        bell.Cut.WaitForAssertion(() => Assert.Equal($"/chat/{Room}", bell.Path));
        Assert.Equal([$"read chat:{Room}"], bell.Api.Sent);
        Assert.Single(bell.Closed);
    }

    [Fact]
    public void Done_and_mark_read_work_from_the_popover_and_Done_can_be_undone()
    {
        using var bell = Open(true, 2, [Chat(), .. Ticket()]);
        bell.Cut.WaitForAssertion(() => Assert.Equal(2, bell.Cut.FindAll(".apple-notif-row").Count));

        bell.Cut.FindAll(".apple-notif-row")[0].QuerySelector("[data-a=read]")!.Click();
        bell.Cut.WaitForAssertion(() => Assert.DoesNotContain("unread", bell.Cut.FindAll(".apple-notif-row")[0].ClassList));
        Assert.Null(bell.Cut.FindAll(".apple-notif-row")[0].QuerySelector("[data-a=read]"));

        bell.Cut.FindAll(".apple-notif-row")[1].QuerySelector("[data-a=done]")!.Click();
        bell.Cut.WaitForAssertion(() => Assert.Single(bell.Cut.FindAll(".apple-notif-row")));
        var card = bell.Toasts.Active.Single(t => t.Undo != null);
        bell.Cut.InvokeAsync(() => bell.Toasts.RunUndoAsync(card.Id));
        bell.Cut.WaitForAssertion(() => Assert.Equal(2, bell.Cut.FindAll(".apple-notif-row").Count));
        Assert.Equal([$"read chat:{Room}", "done ticket:1", "undone ticket:1"], bell.Api.Sent);
        Assert.Empty(bell.Closed);   // the popover stays open
    }

    [Fact]
    public void A_list_that_could_not_be_read_says_so_and_can_be_tried_again()
    {
        var api = default(Api);
        using var bell = Open(open: false, unread: 1, rows: [Chat()]);
        api = bell.Api;
        api.Fail = true;
        bell.Cut.Render(p => p.Add(x => x.Open, true));
        bell.Cut.WaitForAssertion(() => Assert.Contains("Couldn’t load your notifications.", bell.Cut.Find("[role=alert]").TextContent));
        Assert.DoesNotContain("all caught up", bell.Cut.Markup);
        api.Fail = false;
        bell.Cut.Find("[data-a=retry]").Click();
        bell.Cut.WaitForAssertion(() => bell.Cut.Find(".apple-notif-row"));
    }

    [Fact]
    public void Each_open_and_action_reads_the_list_once()
    {
        using var bell = Open(true, 2, signedIn: true, [Chat(), .. Ticket()]);
        int Loads() => bell.Api.Calls.Count(c => c.Contains("/api/notifications/v1/groups?"));
        bell.Cut.WaitForAssertion(() => Assert.Equal(2, bell.Cut.FindAll(".apple-notif-row").Count));
        Assert.Contains(bell.Api.Calls, c => c.Contains("/inbox?"));   // the bell was re-read too
        Assert.Equal(1, Loads());

        bell.Cut.FindAll(".apple-notif-row")[0].QuerySelector("[data-a=read]")!.Click();
        bell.Cut.WaitForAssertion(() => Assert.Equal(2, Loads()));
        bell.Cut.FindAll(".apple-notif-row")[1].QuerySelector("[data-a=done]")!.Click();
        bell.Cut.WaitForAssertion(() => Assert.Equal(3, Loads()));
        bell.Cut.Find("[data-a=readall]").Click();
        bell.Cut.WaitForAssertion(() => Assert.Equal(4, Loads()));
    }

    [Fact]
    public void A_reload_that_fails_keeps_the_rows_on_screen()
    {
        using var bell = Open(true, 2, [Chat(), .. Ticket()]);
        bell.Cut.WaitForAssertion(() => Assert.Equal(2, bell.Cut.FindAll(".apple-notif-row").Count));
        bell.Api.Fail = true;
        bell.Cut.FindAll(".apple-notif-row")[0].QuerySelector("[data-a=read]")!.Click();
        bell.Cut.WaitForAssertion(() => Assert.Equal(2, bell.Api.Calls.Count(c => c.Contains("/groups?"))));
        Assert.Equal(2, bell.Cut.FindAll(".apple-notif-row").Count);
        Assert.Empty(bell.Cut.FindAll("[role=alert]"));
    }

    [Fact]
    public void Nothing_to_show_and_the_way_to_the_page()
    {
        using var bell = Open(true, 0);
        bell.Cut.WaitForAssertion(() => Assert.Contains("You are all caught up.", bell.Cut.Markup));
        Assert.Empty(bell.Cut.FindAll(".apple-notif-unread-badge"));
        bell.Cut.Find("[data-a=all]").Click();
        Assert.Equal("/notifications", bell.Path);
        Assert.Single(bell.Closed);
    }
}
