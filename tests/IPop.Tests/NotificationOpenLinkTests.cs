using System.Net;
using Bunit;
using IPop.Application.Notifications;
using IPop.Web.Components.Files;
using IPop.Web.Components.Notifications;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// /notifications?open={key}, and what "Edits not saved" looks like in the list, the preview and the banner.
public class NotificationOpenLinkTests
{
    private static readonly Guid Copy = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
    private static readonly string Key = $"kept-edit:{Copy}", Url = $"/notifications?open={Key}";

    private sealed class Api : HttpMessageHandler
    {
        public List<FakeRow> Rows { get; } = [];
        /// Known to the server, not on the first page.
        public List<FakeRow> Further { get; } = [];
        public List<string> Reads { get; } = [];
        /// State of the kept copy; null = 404.
        public string? CopyState { get; set; } = "available";
        public bool CopyUnknown { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/notifications/v1/groups") return FakeGroups.List(Rows, req.RequestUri);
            if (path == "/api/notifications/v1/groups/actions")
            {
                var a = await FakeGroups.ReadActionAsync(req, ct);
                Reads.AddRange(a.Keys.Select(k => $"{a.Name} {k}"));
                return FakeGroups.Apply(Rows.Concat(Further).ToList(), a);
            }
            if (path.StartsWith("/api/notifications/v1/groups/"))
            {
                var key = Uri.UnescapeDataString(path["/api/notifications/v1/groups/".Length..]);
                var rows = Rows.Concat(Further).Where(r => r.Key == key).OrderByDescending(r => r.At).ToList();
                return rows.Count == 0 ? new(HttpStatusCode.NotFound) : FakeGroups.Json(new { key, items = rows.Select(r => r.Latest), total = rows.Count });
            }
            if (path == "/api/notifications/v1/preferences") return FakeGroups.Json(new { quietHoursEnabled = false, mutedTypes = "" });
            if (path == $"/api/onlyoffice/kept-edits/{Copy}/download") return new(CopyState == "available" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Gone);
            if (path == $"/api/onlyoffice/kept-edits/{Copy}")
                return CopyUnknown ? new(HttpStatusCode.ServiceUnavailable) : CopyState is null ? new(HttpStatusCode.NotFound)
                    : FakeGroups.Json(new { id = Copy, fileName = "Plan.docx", server = "spj", folder = "/home", reason = "nas_error", state = CopyState, refusedAt = DateTime.UtcNow, expiresAt = DateTime.UtcNow.AddDays(30), sharedEdit = false });
            if (path.EndsWith("/read")) { Reads.Add(path); return FakeGroups.Json(new { }); }
            return new(HttpStatusCode.NotFound);
        }
    }

    private static (BunitContext Ctx, Api Api, NotificationState Notifs, NavigationManager Nav) Start()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.ComponentFactories.AddStub<KeptEditPreview>(p => $"<i class='kept-preview'>{p.Get(x => x.Id)}</i>");
        var api = new Api();
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        var toasts = new ToastService();
        var notifs = new NotificationState(auth, http, toasts, ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(notifs);
        ctx.Services.AddSingleton(new ChatState(auth, http, null, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(new BadgeState(auth));
        ctx.Services.AddSingleton(new NotificationSettingsState());
        ctx.Services.AddSingleton(new OverlayStack());
        ctx.Services.AddSingleton(new PhoneState(ctx.JSInterop.JSRuntime));
        ctx.Services.AddSupplyValueFromQueryProvider();
        return (ctx, api, notifs, ctx.Services.GetRequiredService<NavigationManager>());
    }

    private static FakeRow Mail(string title, int minutesAgo) => new() { Title = title, Body = "text", At = DateTime.UtcNow.AddMinutes(-minutesAgo), TargetUrl = "/mail" };
    private static FakeRow Kept(string? needs = "download", int minutesAgo = 5) => new()
    {
        GroupKey = Key, Type = "system", EventType = KeptEditNotice.EventType, Category = "system", Title = "Edits not saved: Plan.docx",
        Body = "The file on the NAS is unchanged. Download your copy by 28 Jan.", At = DateTime.UtcNow.AddMinutes(-minutesAgo),
        TargetUrl = Url, Needs = needs, NeedsUntil = new DateTime(2027, 1, 28, 3, 0, 0, DateTimeKind.Utc),
    };

    private static string Path(NavigationManager nav) => new Uri(nav.Uri).PathAndQuery;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // not on the page that was loaded
    public void The_link_opens_that_notification_reads_it_and_leaves_the_address_clean(bool further)
    {
        var (ctx, api, _, nav) = Start();
        using var _ctx = ctx;
        api.Rows.Add(Mail("Newest", 1));
        (further ? api.Further : api.Rows).Add(Kept());
        nav.NavigateTo(Url);
        var cut = ctx.Render<Notifications>();

        cut.WaitForAssertion(() => Assert.Equal("Edits not saved: Plan.docx", cut.Find(".notifs-dt-title").TextContent));
        Assert.Equal(Copy.ToString(), cut.Find(".kept-preview").TextContent);
        Assert.Contains("Files ·", cut.Find(".notifs-dt-meta small").TextContent);
        Assert.Empty(cut.FindAll("[data-a=open]"));   // it would lead to itself
        Assert.Equal("/notifications", Path(nav));
        cut.WaitForAssertion(() => Assert.Equal([$"read {Key}"], api.Reads));
    }

    [Fact]
    public async Task The_same_link_works_again_while_the_page_is_open()
    {
        var (ctx, api, _, nav) = Start();
        using var _ctx = ctx;
        api.Rows.AddRange([Mail("Newest", 1), Kept()]);
        var cut = ctx.Render<Notifications>();
        for (var i = 0; i < 2; i++)
        {
            cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".notifs-row").Count));
            cut.FindAll(".notifs-row")[0].Click();
            cut.WaitForAssertion(() => Assert.Equal("Newest", cut.Find(".notifs-dt-title").TextContent));
            await cut.InvokeAsync(() => nav.NavigateTo(Url));
            cut.WaitForAssertion(() => cut.Find(".kept-preview"));
            Assert.Equal("/notifications", Path(nav));
        }
    }

    [Fact]
    public async Task A_done_one_opens_too_and_stays_through_a_refresh()
    {
        var (ctx, api, notifs, nav) = Start();
        using var _ctx = ctx;
        var done = Kept(needs: null);
        (done.IsDone, done.IsRead) = (true, true);
        api.Rows.AddRange([Mail("Newest", 1), done]);
        nav.NavigateTo(Url);
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => cut.Find(".kept-preview"));
        api.Rows.Add(Mail("Just in", 0));
        await cut.InvokeAsync(() => notifs.SetUnread(notifs.UnreadCount + 5));   // the bell's signal: the list is read again
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".notifs-row").Count));
        Assert.NotNull(cut.Find(".kept-preview"));
        Assert.Contains("Move to inbox", cut.Find(".nf-done").TextContent);
    }

    [Fact]
    public void A_link_to_nothing_shows_the_ordinary_list()
    {
        var (ctx, api, _, nav) = Start();
        using var _ctx = ctx;
        api.Rows.Add(Mail("Newest", 1));
        nav.NavigateTo(Url);
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => Assert.Equal("Newest", cut.Find(".notifs-dt-title").TextContent));
        Assert.Equal("/notifications", Path(nav));
        Assert.Empty(api.Reads);
        Assert.Empty(cut.FindAll("[role=alert]"));
    }

    [Theory]
    [InlineData("download", "Download by 28 Jan")]
    [InlineData(null, null)]   // downloaded, saved, expired
    public void The_row_says_until_when_and_that_it_is_from_Files(string? needs, string? chip)
    {
        var (ctx, api, _, _) = Start();
        using var _ctx = ctx;
        api.Rows.Add(Kept(needs));
        var cut = ctx.Render<Notifications>();
        cut.WaitForAssertion(() => Assert.Equal("Files", cut.Find(".notifs-row .nf-src").TextContent));
        Assert.Equal(chip, cut.FindAll(".notifs-row .nf-need").SingleOrDefault()?.TextContent);
        Assert.Empty(cut.FindAll(".nf-dt-tags"));
    }

    // ── Banner ──

    private static NotificationDeliveryState Live(string eventType, string title, string url) => new(Guid.NewGuid(), Guid.NewGuid(), "delivered", "signalr", 1, DateTime.UtcNow,
        null, null, title, "The file on the NAS is unchanged. Download your copy by 28 Jan.", eventType, "high", url);

    private static IRenderedComponent<KeptEditDownloadButton> Button(IRenderedComponent<GlobalNotificationBanner> cut) => cut.FindComponent<KeptEditDownloadButton>();

    [Fact]
    public async Task The_banner_stays_with_the_button_of_Files_and_says_how_the_download_went()
    {
        var (ctx, api, notifs, nav) = Start();
        using var _ctx = ctx;
        var cut = ctx.Render<GlobalNotificationBanner>();
        await cut.InvokeAsync(() =>
        {
            notifs.OnNotificationReceived(Live(KeptEditNotice.EventType, "Edits not saved: Plan.docx", Url));
            foreach (var i in "1234") notifs.OnNotificationReceived(Live("files.shared", "Shared " + i, "/files"));
        });
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll(".apple-banner").Count));
        Assert.Equal([true, false, false], notifs.ActiveBanners.Select(b => b.Stays));   // newer ones never push it out
        Assert.Single(cut.FindAll(".nb-acts"));
        var card = cut.FindAll(".apple-banner")[0];
        Assert.Contains("nb-m-files", card.ClassList);
        Assert.Equal("Files", card.QuerySelector(".nb-mod")!.TextContent);
        Assert.Null(card.QuerySelector(".nb-timer"));

        await cut.InvokeAsync(() => Button(cut).Instance.OnState.InvokeAsync("failed"));
        Assert.Equal("The download didn’t finish. Your copy is still available.", cut.FindAll(".nb-desc")[0].TextContent);
        Assert.Contains("err", cut.FindAll(".nb-desc")[0].ClassList);
        await cut.InvokeAsync(() => Button(cut).Instance.OnState.InvokeAsync("done"));
        Assert.Equal("Your copy is downloaded. The file on the NAS is unchanged.", cut.FindAll(".nb-desc")[0].TextContent);
        await cut.InvokeAsync(() => Button(cut).Instance.OnDone.InvokeAsync());
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".nb-acts")));
        Assert.Single(api.Reads);
    }

    /// The banner stays for hours; meanwhile the document was saved, or the copy is gone.
    [Theory]
    [InlineData("available", "The download didn’t finish. Your copy is still available.", true)]
    [InlineData("editing", "The document is still open. Close it, then try again.", true)]
    [InlineData("saved", "Your edits are in the file on the NAS now, so there is nothing to download.", false)]
    [InlineData("expired", "Your edited copy is no longer available.", false)]
    [InlineData("missing", "Your edited copy is no longer available.", false)]
    [InlineData(null, "Your edited copy is no longer available.", false)]
    [InlineData("unknown", "The download didn’t finish. Your copy is still available.", true)]
    public async Task A_failed_download_says_whether_there_is_still_a_copy(string? state, string text, bool button)
    {
        var (ctx, api, notifs, _) = Start();
        using var _ctx = ctx;
        (api.CopyState, api.CopyUnknown) = (state, state == "unknown");
        var cut = ctx.Render<GlobalNotificationBanner>();
        await cut.InvokeAsync(() => notifs.OnNotificationReceived(Live(KeptEditNotice.EventType, "Edits not saved: Plan.docx", Url)));
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".toast-action")));
        cut.Find(".toast-action").Click();
        cut.WaitForAssertion(() => Assert.Equal(text, cut.Find(".nb-desc").TextContent));
        Assert.Equal(button ? 1 : 0, cut.FindAll(".toast-action").Count);
        Assert.Single(notifs.ActiveBanners);   // it still stays until closed
    }

    [Fact]
    public async Task A_newer_copy_takes_the_place_of_its_older_banner_with_a_fresh_button()
    {
        var (ctx, api, notifs, _) = Start();
        using var _ctx = ctx;
        api.CopyState = "available";
        var cut = ctx.Render<GlobalNotificationBanner>();
        await cut.InvokeAsync(() => notifs.OnNotificationReceived(Live(KeptEditNotice.EventType, "First", Url)));
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".toast-action")));
        cut.Find(".toast-action").Click();
        cut.WaitForAssertion(() => Assert.Contains("Try again", cut.Find(".toast-action").TextContent));

        await cut.InvokeAsync(() =>
        {
            notifs.OnNotificationReceived(Live(KeptEditNotice.EventType, "Second", Url));
            notifs.OnNotificationReceived(Live(KeptEditNotice.EventType, "Another document", $"/notifications?open=kept-edit:{Guid.NewGuid()}"));
        });
        cut.WaitForAssertion(() => Assert.Equal(["Second", "Another document"], cut.FindAll(".nb-title").Select(e => e.TextContent)));
        Assert.All(cut.FindAll(".toast-action"), b => Assert.Equal("Download", b.TextContent.Trim()));
    }

    [Fact]
    public async Task A_click_on_the_card_opens_the_notification()
    {
        var (ctx, _, notifs, nav) = Start();
        using var _ctx = ctx;
        var cut = ctx.Render<GlobalNotificationBanner>();
        await cut.InvokeAsync(() => notifs.OnNotificationReceived(Live(KeptEditNotice.EventType, "Edits not saved: Plan.docx", Url)));
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".apple-banner")));
        cut.Find(".apple-banner").Click();
        cut.WaitForAssertion(() => Assert.Equal(Url, Path(nav)));
        Assert.Empty(notifs.ActiveBanners);
    }
}
