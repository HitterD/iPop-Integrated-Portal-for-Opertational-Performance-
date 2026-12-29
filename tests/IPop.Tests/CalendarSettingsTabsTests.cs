using System.Net;
using System.Text;
using Bunit;
using IPop.Web.Components;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Calendar settings v2 (approved mockup calendar-settings-v2.html): four tabs with an orange dot, Connected calendars (colour dot, count,
/// Sync switch, status, Try again, double-holiday "Keep one", one Connect calendar button + the MDaemon steps) and a plain-English Share tab.
[Collection("AvatarPhotos")]
public class CalendarSettingsTabsTests
{
    private const string Google = "11111111-1111-1111-1111-111111111111";
    private const string Mdaemon = "22222222-2222-2222-2222-222222222222";

    private static object Cal(string id, string name, bool selected, int count, string status, string? color, string? error = null) =>
        new { id, name, selected, count, color, status, error };

    private static object Account(string id, string provider, string email, object[] calendars, bool isInvalid = false, int syncedMinutesAgo = 2) =>
        new { id, provider, accountEmail = email, calendars, defaultPrivate = provider == "google", isInvalid, lastError = (string?)null, lastSyncedAt = DateTime.UtcNow.AddMinutes(-syncedMinutesAgo), invalidatedAt = (DateTime?)null };

    private static string Json(object[] accounts, bool googleConfigured = true) =>
        System.Text.Json.JsonSerializer.Serialize(new { accounts, googleConfigured, mdaemonConfigured = true, mdaemonHost = "mail.example" },
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

    private static string Accounts(bool googleConfigured = true) => Json(
    [
        Account(Google, "google", "me@gmail.com",
        [
            Cal("me@gmail.com", "Personal", true, 14, "synced", "#039be5"),
            Cal("en.indonesian#holiday@group.v.calendar.google.com", "Holidays in Indonesia", true, 17, "synced", "#0b8043"),
            Cal("id.indonesian#holiday@group.v.calendar.google.com", "Hari libur di Indonesia", true, 17, "synced", "#33b679"),
            Cal("team", "Team Offsite", true, 0, "pending", "#f4511e"),
            Cal("fin", "Finance Shared", true, 9, "failed", "#8e24aa", "Permission denied"),
            Cal("bday", "Birthdays", false, 0, "off", "#795548"),
        ]),
        Account(Mdaemon, "mdaemon", "me@santos.co.id", [Cal("/cal/", "Calendar", true, 38, "synced", null)], syncedMinutesAgo: 5),
    ], googleConfigured);

    private static string HealthyOnlyPersonal(bool invalid = false) => Json([Account(Google, "google", "me@gmail.com", [Cal("me@gmail.com", "Personal", true, 3, "synced", "#039be5")], invalid)]);

    private sealed class Server(string accountsJson) : HttpMessageHandler
    {
        /// False = the user has no sharing link yet (GET says so; POST makes one).
        public bool IcsExists { get; set; } = true;
        public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add((request.Method, path, request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            var json = path switch
            {
                "/api/calendar/external/accounts" => accountsJson,
                "/api/calendar/settings" => """{"notifyDelegateChanges":true,"notifyShareRequests":true,"sharingIntroSeen":true}""",
                "/api/calendar/external/ics" when request.Method == HttpMethod.Post => """{"url":"https://ipop.santos.co.id/api/calendar/ics/FULLTOKEN123.ics","includeDetails":false,"maskedUrl":"https://ipop.santos.co.id/api/calendar/ics/•••123.ics"}""",
                "/api/calendar/external/ics" when !IcsExists => """{"exists":false,"includeDetails":false,"lastFetchedAt":null,"createdAt":null,"maskedUrl":null}""",
                "/api/calendar/external/ics" => """{"exists":true,"includeDetails":false,"lastFetchedAt":null,"createdAt":"2026-12-01T00:00:00Z","maskedUrl":"https://ipop.santos.co.id/api/calendar/feed/9fK2…c7a1.ics"}""",
                _ when request.Method == HttpMethod.Patch && path.StartsWith("/api/calendar/external/accounts/") => """{"id":"11111111-1111-1111-1111-111111111111"}""",
                _ => "[]",
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static (BunitContext Ctx, Server Server) Context(string accountsJson)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var server = new Server(accountsJson);
        var http = new HttpClient(server, disposeHandler: false) { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddSingleton<ConfirmService>();
        ctx.Services.AddSingleton<PeopleLinks>();
        ctx.Services.AddScoped<OverlayStack>();
        ctx.Services.AddScoped<PhotoViewerState>();
        return (ctx, server);
    }

    private static IRenderedComponent<CalendarSettingsSheet> Open(BunitContext ctx) =>
        ctx.Render<CalendarSettingsSheet>(p => p.Add(x => x.Open, true));

    private static void Tab(IRenderedComponent<CalendarSettingsSheet> cut, string label) =>
        cut.FindAll("[role=tab]").First(b => b.TextContent.Trim() == label).Click();

    [Fact]
    public void Drawer_has_four_tabs_and_opens_on_General()
    {
        var (ctx, _) = Context(Accounts());
        using var _c = ctx;
        var cut = Open(ctx);
        cut.WaitForElement(".cs-tabs");

        Assert.Equal(["General", "Connected calendars", "Share (ICS)", "Notifications"], cut.FindAll("[role=tab]").Select(b => b.TextContent.Trim()));
        Assert.Equal("General", cut.Find("[role=tab][aria-selected=true]").TextContent.Trim());
        Assert.Contains("Who can see my calendar", cut.Markup);
        Assert.Contains("Preview", cut.Markup);
        Assert.NotNull(cut.Find(".cs-sec[aria-label=Display]"));
        Assert.DoesNotContain("Connected calendars", cut.Find(".cs-body").TextContent);
        Assert.Contains("Changes save automatically", cut.Find(".cs-foot").TextContent);

        Tab(cut, "Notifications");
        Assert.Contains("Someone asks to see more", cut.Find(".cs-body").TextContent);
        Assert.DoesNotContain("Who can see my calendar", cut.Find(".cs-body").TextContent);
    }

    [Fact]
    public void Orange_dot_shows_on_Connected_calendars_when_a_calendar_failed_or_two_holiday_calendars_are_on()
    {
        var (ctx, _) = Context(Accounts());
        using var _c = ctx;
        var cut = Open(ctx);
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[role=tab]:nth-child(2) .cal-recon-dot")));
        Assert.Single(cut.FindAll(".cs-tabs .cal-recon-dot"));
    }

    [Fact]
    public void Orange_dot_is_hidden_when_everything_is_healthy()
    {
        var (ctx, server) = Context(HealthyOnlyPersonal());
        using var _c = ctx;
        var cut = Open(ctx);
        cut.WaitForAssertion(() => Assert.Contains(server.Requests, r => r.Path == "/api/calendar/external/accounts"));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".cs-tabs .cal-recon-dot")));
    }

    [Fact]
    public void Dot_goes_for_a_failed_calendar_alone_and_for_a_reconnect()
    {
        var failedOnly = Json([Account(Google, "google", "me@gmail.com", [Cal("a", "Personal", true, 3, "synced", "#039be5"), Cal("fin", "Finance Shared", true, 9, "failed", "#8e24aa", "Network timeout")])]);
        var (ctx, _) = Context(failedOnly);
        using var _c = ctx;
        var cut = Open(ctx);
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".cs-tabs .cal-recon-dot")));

        var (ctx2, _) = Context(Json([Account(Mdaemon, "mdaemon", "me@santos.co.id", [Cal("/cal/", "Calendar", true, 38, "synced", null)], isInvalid: true)]));
        using var _c2 = ctx2;
        var cut2 = Open(ctx2);
        cut2.WaitForAssertion(() => Assert.Single(cut2.FindAll(".cs-tabs .cal-recon-dot")));
    }

    [Fact]
    public void Connected_calendars_show_colour_count_sync_switch_and_status_per_calendar()
    {
        var (ctx, _) = Context(Accounts());
        using var _c = ctx;
        var cut = Open(ctx);
        cut.WaitForElement("[role=tab]");
        Tab(cut, "Connected calendars");
        cut.WaitForElement(".cs-cal");

        var rows = cut.FindAll(".cs-cal");
        Assert.Equal(7, rows.Count);                      // 6 Google calendars + 1 MDaemon
        var personal = rows[0];
        Assert.Contains("--c:#039be5", personal.GetAttribute("style"));
        Assert.Contains("14 events", personal.TextContent);
        Assert.Contains("Synced", personal.TextContent);
        Assert.Equal("true", personal.QuerySelector("[role=switch]")!.GetAttribute("aria-checked"));
        Assert.Equal("Sync Personal", personal.QuerySelector("[role=switch]")!.GetAttribute("aria-label"));
        Assert.Contains("Pending", rows[3].TextContent);
        Assert.Contains("Waiting for the first sync", rows[3].TextContent);
        Assert.Contains("Failed · Permission denied", rows[4].TextContent);
        Assert.Contains("9 events", rows[4].TextContent);
        Assert.Contains("bad", rows[4].ClassName);
        Assert.NotNull(rows[4].QuerySelector("button.retry"));
        Assert.Contains("Off", rows[5].TextContent);
        Assert.Contains("off", rows[5].ClassName);
        Assert.Equal("false", rows[5].QuerySelector("[role=switch]")!.GetAttribute("aria-checked"));
        Assert.Equal(1, cut.FindAll("button.retry").Count);   // only the failed calendar offers Try again
        Assert.Contains("--c:#ae3ec9", rows[6].GetAttribute("style"));   // MDaemon keeps its own colour
        Assert.Empty(cut.FindAll("input[type=checkbox]"));

        // account level: attention count, Private switch, last checked, Sync now, Disconnect stay
        Assert.Contains("1 needs attention", cut.Find(".acct-head-st").TextContent);
        Assert.Equal(2, cut.FindAll("[aria-label$='are Private']").Count);
        Assert.Contains("Last checked 2 min ago", cut.Markup);
        Assert.Equal(2, cut.FindAll("button").Count(b => b.TextContent.Contains("Sync now")));
        Assert.Equal(2, cut.FindAll("button").Count(b => b.TextContent.Trim() == "Disconnect"));
    }

    [Fact]
    public void Turning_a_Sync_switch_off_sends_the_remaining_calendars()
    {
        var (ctx, server) = Context(Accounts());
        using var _c = ctx;
        var cut = Open(ctx);
        cut.WaitForElement("[role=tab]");
        Tab(cut, "Connected calendars");
        cut.WaitForElement(".cs-cal");

        cut.Find("[aria-label='Sync Team Offsite']").Click();
        cut.WaitForAssertion(() => Assert.Contains(server.Requests, r => r.Method == HttpMethod.Patch));
        var body = server.Requests.Last(r => r.Method == HttpMethod.Patch).Body!;
        Assert.DoesNotContain("\"team\"", body);
        Assert.Contains("\"me@gmail.com\"", body);
    }

    [Fact]
    public void Two_holiday_calendars_show_a_warning_and_Keep_one_asks_inline_then_turns_the_other_off()
    {
        var (ctx, server) = Context(Accounts());
        using var _c = ctx;
        var cut = Open(ctx);
        cut.WaitForElement("[role=tab]");
        Tab(cut, "Connected calendars");
        cut.WaitForElement(".cs-dup");

        var warn = cut.Find(".cs-dup");
        Assert.Contains("Two holiday calendars are on", warn.TextContent);
        Assert.Contains("Holidays in Indonesia and Hari libur di Indonesia", warn.TextContent);
        Assert.Contains("Keep just one.", warn.TextContent);
        Assert.Contains("Keep one", warn.QuerySelectorAll("button").Select(b => b.TextContent.Trim()));
        Assert.Contains("Keep both", warn.QuerySelectorAll("button").Select(b => b.TextContent.Trim()));

        cut.FindAll(".cs-dup button").First(b => b.TextContent.Trim() == "Keep one").Click();
        var pick = cut.Find(".cs-dup[role=group]");
        Assert.Contains("Which holiday calendar do you want to keep?", pick.TextContent);
        Assert.Contains("Names in English · 17 events", pick.TextContent);
        Assert.Contains("Names in Indonesian · 17 events", pick.TextContent);
        Assert.Equal(2, pick.QuerySelectorAll("input[type=radio]").Length);

        cut.FindAll(".cs-pick input[type=radio]")[1].Change(true);   // keep the Indonesian one
        cut.FindAll(".cs-dup button").First(b => b.TextContent.Trim() == "Keep this one").Click();

        cut.WaitForAssertion(() => Assert.Contains(server.Requests, r => r.Method == HttpMethod.Patch));
        var body = server.Requests.Last(r => r.Method == HttpMethod.Patch).Body!;
        Assert.Contains("id.indonesian#holiday@group.v.calendar.google.com", body);
        Assert.DoesNotContain("en.indonesian#holiday", body);
        Assert.Contains("me@gmail.com", body);
    }

    [Fact]
    public void Keep_one_can_be_cancelled_and_Keep_both_hides_the_warning_for_that_pair()
    {
        var (ctx, _) = Context(Accounts());
        using var _c = ctx;
        var cut = Open(ctx);
        cut.WaitForElement("[role=tab]");
        Tab(cut, "Connected calendars");
        cut.WaitForElement(".cs-dup");

        cut.FindAll(".cs-dup button").First(b => b.TextContent.Trim() == "Keep one").Click();
        cut.FindAll(".cs-dup button").First(b => b.TextContent.Trim() == "Cancel").Click();
        Assert.Contains("Two holiday calendars are on", cut.Find(".cs-dup").TextContent);

        cut.FindAll(".cs-dup button").First(b => b.TextContent.Trim() == "Keep both").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".cs-dup")));
        Assert.DoesNotContain("Check holidays", cut.Markup);
    }

    [Fact]
    public void One_Connect_calendar_button_offers_only_Outlook_Calendar_and_it_shows_four_steps()
    {
        var (ctx, _) = Context(Accounts());
        using var _c = ctx;
        var cut = Open(ctx);
        cut.WaitForElement("[role=tab]");
        Tab(cut, "Connected calendars");
        cut.WaitForElement(".cs-connect");

        Assert.DoesNotContain("Connect MDaemon (App Password)", cut.Markup);
        Assert.DoesNotContain("Connect Google", cut.Markup);
        Assert.Single(cut.FindAll("button").Where(b => b.TextContent.Contains("Connect calendar")));
        cut.Find(".cs-connect > button").Click();
        var menu = cut.Find("[role=menu][aria-label='Connect a calendar']");
        Assert.DoesNotContain("Google", menu.TextContent);
        var choice = Assert.Single(cut.FindAll("[role=menuitem]"));
        Assert.Equal("Outlook Calendar", choice.QuerySelector("b")!.TextContent);
        Assert.Contains("Your office email calendar (MDaemon), with an App Password.", choice.TextContent);
        Assert.Contains("Your normal mailbox password is never used.", menu.TextContent);

        choice.Click();
        cut.WaitForElement(".cs-steps");
        Assert.Contains("Connect Outlook Calendar", cut.Find(".cs-conn-form h3").TextContent);
        Assert.Equal(4, cut.FindAll(".cs-steps li").Count);
        Assert.Contains("Open MDaemon Webmail", cut.Find(".cs-steps").TextContent);
        Assert.Equal(["Options", "Security", "App Passwords"], cut.FindAll(".cs-steps .path em").Select(e => e.TextContent));
        Assert.Contains("Paste it below", cut.Find(".cs-steps").TextContent);
        Assert.Contains("Connected calendars", cut.Find(".cs-back").TextContent);

        cut.Find(".cs-back").Click();
        cut.WaitForElement(".cs-connect");
        Assert.Empty(cut.FindAll(".cs-steps"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Someone_without_a_google_account_sees_no_google_on_any_tab(bool hasOffice)
    {
        var (ctx, _) = Context(Json(hasOffice ? [Account(Mdaemon, "mdaemon", "me@santos.co.id", [Cal("/cal/", "Calendar", true, 38, "synced", null)])] : []));
        using var _c = ctx;
        var cut = Open(ctx);
        cut.WaitForElement("[role=tab]");
        foreach (var tab in new[] { "General", "Connected calendars", "Share (ICS)", "Notifications" })
        {
            Tab(cut, tab);
            if (tab == "Connected calendars")
            {
                cut.WaitForElement(".cs-connect").QuerySelector("button")!.Click();
                Assert.Single(cut.FindAll("[role=menuitem]"));
            }
            cut.WaitForAssertion(() => Assert.DoesNotContain("Google", cut.Markup));
        }
    }

    [Fact]
    public void A_stopped_google_account_offers_only_Disconnect_and_never_Reconnect()
    {
        var (ctx, server) = Context(HealthyOnlyPersonal(invalid: true));
        using var _c = ctx;
        var cut = Open(ctx);
        cut.WaitForElement("[role=tab]");
        Tab(cut, "Connected calendars");
        var card = cut.WaitForElement(".acct.src-ext-google");
        Assert.Contains("me@gmail.com", card.TextContent);
        Assert.Contains("Sync stopped", card.TextContent);
        Assert.DoesNotContain("Reconnect", cut.Markup);
        Assert.DoesNotContain("until you reconnect", cut.Markup);
        Assert.Empty(cut.FindAll(".cs-tabs .cal-recon-dot"));
        Assert.Empty(cut.FindAll(".acct.src-ext-google [role=switch]"));
        Assert.Equal("Disconnect", Assert.Single(cut.FindAll(".acct.src-ext-google button")).TextContent.Trim());

        cut.Find(".acct.src-ext-google button").Click();
        var confirm = ctx.Services.GetRequiredService<ConfirmService>();
        cut.WaitForAssertion(() => Assert.Contains("Google Calendar can't be added again after this.", confirm.Current!.Body));
        confirm.Resolve(true);
        cut.WaitForAssertion(() => Assert.Contains(server.Requests, r => r.Method == HttpMethod.Delete && r.Path == $"/api/calendar/external/accounts/{Google}"));
    }

    [Fact]
    public void Share_tab_uses_plain_English_and_no_ICS_words_inside_the_card()
    {
        var (ctx, _) = Context(Accounts());
        using var _c = ctx;
        var cut = Open(ctx);
        cut.WaitForElement("[role=tab]");
        Assert.Equal("Share (ICS)", cut.FindAll("[role=tab]")[2].TextContent.Trim());   // the tab name stays for support and IT
        Tab(cut, "Share (ICS)");
        cut.WaitForElement(".cs-group.feed .urlbox");

        var body = cut.Find(".cs-body").TextContent;
        Assert.Contains("Share my calendar", body);
        Assert.Contains("Share on Outlook Calendar", body);
        Assert.Contains("Internal link", body);
        Assert.Contains("Anyone who has this link can open it, from any network. Share it with care.", body);
        Assert.DoesNotContain("Office network", body);          // the server does not check the network (PR #60): never promise it
        Assert.DoesNotContain("inside the office", body);
        Assert.Contains("What people can see", body);
        Assert.Contains("Show Busy only", body);
        Assert.Contains("Show titles & locations", body);
        // Only a masked preview exists: nothing to copy, and no button that says Copy but resets the link.
        Assert.DoesNotContain("Copy link", body);
        Assert.Equal(1, cut.FindAll(".feed-body button").Count(b => b.TextContent.Trim() == "Reset link"));
        Assert.Contains("Reset link", body);
        Assert.Contains("Turn off", body);
        Assert.Contains("Not opened yet", body);
        Assert.Contains("gives you a new link and the old one stops working", body);
        foreach (var jargon in new[] { "ICS", "URL", "Regenerate", "Revoke", "Internal URL", "Include", "Details", "Last fetched", "Calendar feed" })
            Assert.DoesNotContain(jargon, body);
        Assert.Equal("true", cut.FindAll(".share-pick .cal-seg-item")[0].GetAttribute("aria-pressed"));
    }

    [Fact]
    public void A_new_sharing_link_shows_Copy_link_once_and_says_it_opens_from_any_network()
    {
        var (ctx, server) = Context(Accounts());
        using var _c = ctx;
        server.IcsExists = false;
        var cut = Open(ctx);
        cut.WaitForElement("[role=tab]");
        Tab(cut, "Share (ICS)");
        cut.WaitForElement(".feed-body .cal-btn");
        cut.FindAll(".feed-body button").First(b => b.TextContent.Contains("Create link")).Click();
        cut.WaitForElement(".urlbox-in");

        Assert.Equal("https://ipop.santos.co.id/api/calendar/ics/FULLTOKEN123.ics", cut.Find(".urlbox-in").GetAttribute("value"));
        Assert.Contains("Copy link", cut.Find(".urlbox").TextContent);
        Assert.Contains("shows the full link only once", cut.Find(".feed-once").TextContent);
        Assert.DoesNotContain("Office network", cut.Find(".cs-body").TextContent);
    }
}
