using System.Net;
using Bunit;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The open row when something is done to it elsewhere (the Notifier, another tab): smoke 653.
public class NotificationSelectedRowTests
{
    private sealed class Api : HttpMessageHandler
    {
        public List<FakeRow> Rows { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/notifications/v1/groups") return Task.FromResult(FakeGroups.List(Rows, req.RequestUri));
            if (path.StartsWith("/api/notifications/v1/groups/"))
            {
                var key = Uri.UnescapeDataString(path["/api/notifications/v1/groups/".Length..]);
                var rows = Rows.Where(r => r.Key == key).OrderByDescending(r => r.At).ToList();
                return Task.FromResult(rows.Count == 0 ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : FakeGroups.Json(new { key, items = rows.Select(r => r.Latest), total = rows.Count }));
            }
            if (path == "/api/notifications/v1/inbox/existing") return Task.FromResult(FakeGroups.Json(Rows.Select(r => r.Id)));
            if (path == "/api/notifications/v1/preferences") return Task.FromResult(FakeGroups.Json(new { quietHoursEnabled = false, mutedTypes = "" }));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static (BunitContext Ctx, Api Api, NotificationState Notifs, IRenderedComponent<Notifications> Cut) Open(params FakeRow[] rows)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var api = new Api();
        api.Rows.AddRange(rows);
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        var toasts = new ToastService();
        var notifs = new NotificationState(auth, http, toasts, ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(notifs);
        ctx.Services.AddSingleton(new BadgeState(auth));
        ctx.Services.AddSingleton(new NotificationSettingsState());
        ctx.Services.AddSingleton(new OverlayStack());
        ctx.Services.AddSingleton(new PhoneState(ctx.JSInterop.JSRuntime));
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => Assert.Equal(rows.Length, cut.FindAll(".notifs-row").Count));
        return (ctx, api, notifs, cut);
    }

    private static FakeRow Row(string title, int minutesAgo) => new() { Title = title, Body = "text of " + title, At = DateTime.UtcNow.AddMinutes(-minutesAgo), TargetUrl = "/mail" };

    private static List<string> Titles(IRenderedComponent<Notifications> cut) => cut.FindAll(".notifs-row .notifs-row-title").Select(e => e.TextContent).ToList();

    /// The signal the other app's action sends: the bell's number changes and the page reads its list again.
    private static Task Elsewhere(IRenderedComponent<Notifications> cut, NotificationState notifs) => cut.InvokeAsync(() => notifs.SetUnread(notifs.UnreadCount == 1 ? 0 : 1));

    [Theory]
    [InlineData("snooze")]
    [InlineData("done")]
    public async Task The_open_row_leaves_when_it_is_snoozed_or_done_elsewhere(string what)
    {
        var (ctx, api, notifs, cut) = Open(Row("Open one", 1), Row("Other", 2));
        using var _ = ctx;
        cut.WaitForAssertion(() => Assert.Contains("sel", cut.FindAll(".notifs-row")[0].ClassList));

        if (what == "snooze") api.Rows[0].SnoozedUntil = DateTime.UtcNow.AddHours(1); else api.Rows[0].IsDone = true;
        await Elsewhere(cut, notifs);

        cut.WaitForAssertion(() => Assert.Equal(["Other"], Titles(cut)));
        cut.WaitForAssertion(() => Assert.Equal("Other", cut.Find(".notifs-dt-title").TextContent));
    }

    [Fact]
    public async Task The_open_row_that_is_only_read_elsewhere_stays_and_shows_it()
    {
        var (ctx, api, notifs, cut) = Open(Row("Open one", 1), Row("Other", 2));
        using var _ = ctx;
        cut.Find(".notifs-nav-item.k-unread").Click();
        cut.WaitForAssertion(() => Assert.Contains("unread", cut.FindAll(".notifs-row")[0].ClassList));

        api.Rows[0].IsRead = true;
        await Elsewhere(cut, notifs);

        cut.WaitForAssertion(() => Assert.DoesNotContain("unread", cut.FindAll(".notifs-row")[0].ClassList));
        Assert.Equal(["Open one", "Other"], Titles(cut));
    }

    [Fact]
    public async Task In_the_snoozed_view_the_open_row_leaves_when_it_is_brought_back_elsewhere()
    {
        var (ctx, api, notifs, cut) = Open(Row("Later one", 1), Row("Other", 2));
        using var _ = ctx;
        api.Rows[0].SnoozedUntil = DateTime.UtcNow.AddHours(1);
        cut.Find(".notifs-nav-item.k-snoozed").Click();
        cut.WaitForAssertion(() => Assert.Equal(["Later one"], Titles(cut)));
        cut.FindAll(".notifs-row")[0].Click();

        api.Rows[0].SnoozedUntil = null;
        await Elsewhere(cut, notifs);

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".notifs-row")));
    }
}
