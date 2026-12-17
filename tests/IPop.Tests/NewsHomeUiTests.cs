using Bunit;
using IPop.Web.Components.News;
using IPop.Web.Components.Phone.News;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// News & Memos home, approved mockup A1-A3 (BIGIS 191 / item 195): featured banner + Latest, All news grid, memo ribbon.
public class NewsHomeUiTests
{
    private static NewsSummaryDto Post(string title, string type = "news", bool pinned = false, bool read = true, bool ack = false, bool acked = false,
        DateTime? due = null, int views = 0, int version = 1, string summary = "", int minutesAgo = 0) =>
        new(Guid.NewGuid(), type, title, "published", "Jane Smith", "SECRET-NIK", null, DateTime.UtcNow.AddMinutes(-minutesAgo), pinned, null, ack, [], acked,
            DateTime.UtcNow.AddMinutes(-minutesAgo), DateTime.UtcNow, Summary: summary, IsRead: read, ViewCount: views, AckDueAt: due, ContentVersion: version);

    private static BunitContext Ctx(HttpMessageHandler? handler = null)
    {
        var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(handler ?? new Recorder([])) { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(http); ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        return ctx;
    }

    /// Hands out canned paged results and remembers the request URLs.
    private sealed class Recorder(IReadOnlyList<NewsSummaryDto> items, int total = -1) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Urls.Add(req.RequestUri!.PathAndQuery);
            var body = new PagedNewsResult<NewsSummaryDto>(items, total < 0 ? items.Count : total, 1, 20);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(body) });
        }
    }

    // ── A1 ───────────────────────────────────────────────────────────────────

    [Fact]
    public void A1_featured_card_has_text_below_the_picture_and_four_latest_cards()
    {
        using var ctx = Ctx();
        var feature = Post("Big news", pinned: true, read: false, views: 214, summary: "Two lines of summary");
        var others = Enumerable.Range(1, 6).Select(i => Post($"Story {i}", read: i != 1, minutesAgo: i)).ToList();
        var cut = ctx.Render<NewsHome>(p => p.Add(x => x.Items, [feature, .. others]));

        var card = cut.Find(".nh-feature.v2");
        Assert.Empty(cut.FindAll(".nh-shade, .nh-ftxt"));                    // no overlay on the picture
        Assert.Empty(card.QuerySelectorAll(".nh-pic .nh-ftitle, .nh-pic .nh-fsum, .nh-pic .nh-fmeta"));
        var text = card.QuerySelector(".nh-ftxt2")!;
        Assert.Contains("Big news", text.QuerySelector(".nh-ftitle")!.TextContent);
        Assert.NotNull(text.QuerySelector(".nh-ftitle .nh-udot"));              // unread dot
        Assert.Contains("Pinned", text.QuerySelector(".nh-pinned")!.TextContent);
        Assert.Contains("Company news", text.QuerySelector(".nh-chip")!.TextContent);
        Assert.Contains("Two lines of summary", text.QuerySelector(".nh-fsum")!.TextContent);
        var meta = text.QuerySelector(".nh-fmeta")!.TextContent;
        Assert.Contains("Jane Smith", meta); Assert.Contains("214 views", meta);
        Assert.NotNull(text.QuerySelector(".nh-fmeta svg, .nh-fmeta [data-lucide=eye]"));
        Assert.DoesNotContain("SECRET-NIK", cut.Markup);

        Assert.Equal("Latest", cut.Find(".nh-side.v2 .nh-side-h").TextContent.Trim());
        var minis = cut.FindAll(".nh-side.v2 .nh-mini");
        Assert.Equal(4, minis.Count);
        Assert.Contains("unread", minis[0].ClassList);                         // Story 1 is unread: dot + bold title class
        Assert.NotNull(minis[0].QuerySelector(".nh-udot"));
        Assert.DoesNotContain("unread", minis[1].ClassList);
    }

    [Fact]
    public void A1_condolence_is_never_the_featured_story_even_when_pinned_or_newest()
    {
        using var ctx = Ctx();
        var sad = Post("Turut berduka cita", "condolence", pinned: true);
        var duka = Post("Legacy duka", "duka");
        var news = Post("Real story", minutesAgo: 30);
        var cut = ctx.Render<NewsHome>(p => p.Add(x => x.Items, [sad, duka, news]));

        Assert.Contains("Real story", cut.Find(".nh-feature .nh-ftitle").TextContent);
        Assert.Equal(2, cut.FindAll(".nh-side .nh-mini").Count);               // the condolences sit in Latest, calm
        Assert.Equal([news.Id], NewsHome.HeroIds([sad, news]).Where(i => i == news.Id));
        Assert.Empty(cut.FindAll(".nh-feature.k-con"));

        // Only condolences: nothing to feature.
        cut.Render(p => p.Add(x => x.Items, [sad, duka]));
        Assert.Empty(cut.FindAll(".nh-feature"));
    }

    // ── A2 ───────────────────────────────────────────────────────────────────

    private static NewsCountsDto Counts() => new(25, 4, 1, 0, 1, 0, 0, false,
        new Dictionary<string, int> { ["news"] = 9, ["memo"] = 7, ["announcement"] = 6, ["condolence"] = 3 },
        new Dictionary<string, int> { ["news"] = 1, ["memo"] = 2, ["announcement"] = 1, ["condolence"] = 0 });

    [Fact]
    public void A2_all_news_has_header_counts_tabs_switch_and_no_duplicate_of_the_hero()
    {
        using var ctx = Ctx();
        var feed = Enumerable.Range(0, 12).Select(i => Post($"Post {i:00}", i % 3 == 0 ? "memo" : "news", pinned: i == 0, read: i % 4 != 0,
            ack: i == 3, acked: false, due: i == 3 ? DateTime.UtcNow.AddDays(2) : null, minutesAgo: i)).ToList();
        var cut = ctx.Render<NewsAllNews>(p => p.Add(x => x.Counts, Counts()).Add(x => x.Feed, feed).Add(x => x.FeedTotal, 25).Add(x => x.FeedHasMore, true));

        Assert.Equal("All news", cut.Find(".nh-sec h3").TextContent);
        Assert.Contains("25 posts · 4 unread", cut.Find(".nh-sec span").TextContent);
        var tabs = cut.FindAll(".nh-cats .nm-tab");
        Assert.Equal(["All25", "Company news9", "Memos7", "Announcements6", "Condolences3"], tabs.Select(t => t.TextContent.Trim()).ToArray());
        Assert.Equal("true", tabs[0].GetAttribute("aria-pressed"));
        Assert.Equal("false", cut.Find(".nh-unonly .cs-switch").GetAttribute("aria-checked"));
        Assert.Equal("switch", cut.Find(".nh-unonly .cs-switch").GetAttribute("role"));

        // Hero shows the featured post + 4 Latest; the grid shows the other 7 of the 12 loaded (nothing twice).
        var hero = NewsHome.HeroIds(feed);
        Assert.Equal(5, hero.Count);
        var cards = cut.FindAll(".nh-grid > .nh-card:not(.skelc)");
        Assert.Equal(7, cards.Count);
        Assert.All(feed.Where(p => hero.Contains(p.Id)), p => Assert.DoesNotContain(cards, c => c.TextContent.Contains(p.Title)));
        Assert.Equal("Showing 12 of 25 · more load as you scroll", cut.Find(".nh-loading").TextContent.Trim());
    }

    [Fact]
    public void A2_unread_cards_show_dot_label_bold_class_and_memos_show_acknowledge_state()
    {
        using var ctx = Ctx();
        var feed = new List<NewsSummaryDto> { Post("Feature", pinned: true) };
        feed.AddRange(Enumerable.Range(0, 4).Select(i => Post($"Latest {i}", minutesAgo: i + 1)));
        var unread = Post("Unread card", read: false, minutesAgo: 20);
        var due = Post("Memo due", "memo", ack: true, due: new DateTime(2030, 1, 4, 12, 0, 0, DateTimeKind.Utc), minutesAgo: 21);
        var done = Post("Memo done", "memo", ack: true, acked: true, minutesAgo: 22);
        feed.AddRange([unread, due, done]);
        var cut = ctx.Render<NewsAllNews>(p => p.Add(x => x.Counts, Counts()).Add(x => x.Feed, feed).Add(x => x.FeedTotal, feed.Count));

        var u = cut.FindAll(".nh-card").Single(c => c.TextContent.Contains("Unread card"));
        Assert.Contains("unread", u.ClassList);
        Assert.NotNull(u.QuerySelector(".nh-ctitle .nh-udot"));
        Assert.Equal("Unread", u.QuerySelector(".nh-new")!.TextContent);
        Assert.Contains("Acknowledge by", cut.FindAll(".nh-card").Single(c => c.TextContent.Contains("Memo due")).TextContent);
        Assert.Contains("Acknowledged", cut.FindAll(".nh-card").Single(c => c.TextContent.Contains("Memo done")).TextContent);
        Assert.DoesNotContain("unread", cut.FindAll(".nh-card").Single(c => c.TextContent.Contains("Memo done")).ClassList);
        Assert.Equal("Showing all 8 posts", cut.Find(".nh-loading").TextContent.Trim());
    }

    [Fact]
    public void A2_tab_and_switch_report_the_choice_and_counts_follow_unread_only()
    {
        using var ctx = Ctx(new Recorder([]));
        string? cat = null; bool? unread = null;
        var cut = ctx.Render<NewsAllNews>(p => p.Add(x => x.Counts, Counts()).Add(x => x.Feed, [Post("A")]).Add(x => x.FeedTotal, 1)
            .Add(x => x.CatChanged, c => cat = c).Add(x => x.UnreadOnlyChanged, u => unread = u));
        cut.FindAll(".nh-cats .nm-tab")[2].Click();
        Assert.Equal("memo", cat);
        cut.Find(".nh-unonly .cs-switch").Click();
        Assert.True(unread);

        // Unread only: the tabs count unread posts.
        cut.Render(p => p.Add(x => x.UnreadOnly, true).Add(x => x.Cat, ""));
        Assert.Equal(["All4", "Company news1", "Memos2", "Announcements1", "Condolences0"], cut.FindAll(".nh-cats .nm-tab").Select(t => t.TextContent.Trim()).ToArray());
        Assert.Equal("true", cut.Find(".nh-unonly .cs-switch").GetAttribute("aria-checked"));
    }

    [Fact]
    public void A2_filtered_list_asks_the_api_for_type_and_unread_with_pages_of_20()
    {
        var items = Enumerable.Range(0, 20).Select(i => Post($"Memo {i:00}", "memo", read: false, minutesAgo: i)).ToList();
        var rec = new Recorder(items, total: 45);
        using var ctx = Ctx(rec);
        var cut = ctx.Render<NewsAllNews>(p => p.Add(x => x.Counts, Counts()).Add(x => x.Feed, [Post("Other")]).Add(x => x.FeedTotal, 1)
            .Add(x => x.Cat, "memo").Add(x => x.UnreadOnly, true));

        cut.WaitForAssertion(() => Assert.Equal(20, cut.FindAll(".nh-grid > .nh-card:not(.skelc)").Count));
        var url = Assert.Single(rec.Urls);
        Assert.Contains("type=memo", url); Assert.Contains("view=unread", url); Assert.Contains("page=1", url); Assert.Contains("pageSize=20", url);
        Assert.Equal("Showing 20 of 45 · more load as you scroll", cut.Find(".nh-loading").TextContent.Trim());
        Assert.DoesNotContain("Other", cut.Markup);                             // the filtered list does not borrow the page feed
    }

    [Fact]
    public void A2_filtered_list_with_no_match_says_so()
    {
        using var ctx = Ctx(new Recorder([]));
        var cut = ctx.Render<NewsAllNews>(p => p.Add(x => x.Counts, Counts()).Add(x => x.Feed, [Post("A")]).Add(x => x.FeedTotal, 1).Add(x => x.UnreadOnly, true));
        cut.WaitForAssertion(() => Assert.Contains("You're all caught up", cut.Find(".news-empty").TextContent));
    }

    // ── A3 ───────────────────────────────────────────────────────────────────

    private static NewsSummaryDto Memo(string title, int version = 3, DateTime? due = null) => Post(title, "memo", ack: true, due: due ?? DateTime.UtcNow.AddDays(3), version: version, read: false);

    [Fact]
    public void A3_ribbon_shows_one_memo_with_counter_nav_open_and_locked_ack()
    {
        using var ctx = Ctx();
        var a = Memo("Jadwal libur"); var b = Memo("Second memo");
        var cut = ctx.Render<NewsMemoRibbon>(p => p.Add(x => x.Items, [a, b]).Add(x => x.Total, 2).Add(x => x.IsOpened, _ => false));

        var rb = cut.Find(".nm-ribbon");
        Assert.DoesNotContain("ph", rb.ClassList);
        Assert.Contains("Memo · acknowledge by", cut.Find(".rb-k").TextContent);
        Assert.Equal("Jadwal libur", cut.Find(".rb-tx b").TextContent);
        Assert.Equal("1 of 2", cut.Find(".rb-n").TextContent);
        Assert.Equal("Open memo", cut.Find(".rb-open").TextContent.Trim());
        var ack = cut.Find(".rb-ack");
        Assert.Equal("I've read this", ack.TextContent.Trim());
        Assert.True(ack.HasAttribute("disabled"));                                   // locked: the memo was not opened
        Assert.Equal("Open the memo first", ack.GetAttribute("title"));
        Assert.Contains("Open the memo first", cut.Find("#rb-ack-hint").TextContent);
        Assert.Equal("rb-ack-hint", ack.GetAttribute("aria-describedby"));

        cut.Find("button[aria-label='Next memo']").Click();
        Assert.Equal("Second memo", cut.Find(".rb-tx b").TextContent);
        Assert.Equal("2 of 2", cut.Find(".rb-n").TextContent);
        cut.Find("button[aria-label='Previous memo']").Click();
        Assert.Equal("Jadwal libur", cut.Find(".rb-tx b").TextContent);
    }

    [Fact]
    public void A3_ack_is_disabled_until_that_memo_is_opened_then_acknowledges_exactly_that_memo()
    {
        using var ctx = Ctx();
        var memo = Memo("Jadwal libur", version: 4);
        var opened = new HashSet<(Guid, int)>();
        NewsSummaryDto? acked = null; Guid? openedId = null;
        var cut = ctx.Render<NewsMemoRibbon>(p => p.Add(x => x.Items, [memo]).Add(x => x.Total, 1)
            .Add(x => x.IsOpened, m => opened.Contains((m.Id, m.ContentVersion)))
            .Add(x => x.OnOpen, id => { openedId = id; opened.Add((memo.Id, memo.ContentVersion)); })
            .Add(x => x.OnAck, m => acked = m));

        Assert.Empty(cut.FindAll(".rb-nav"));                                        // one memo: no counter or arrows
        cut.Find(".rb-ack").Click();                                                // a disabled button does nothing
        Assert.Null(acked);

        cut.Find(".rb-open").Click();
        Assert.Equal(memo.Id, openedId);
        cut.Render();                                                               // the page re-renders after opening
        Assert.False(cut.Find(".rb-ack").HasAttribute("disabled"));
        Assert.Empty(cut.FindAll("#rb-ack-hint"));
        cut.Find(".rb-ack").Click();
        Assert.Equal(memo.Id, acked?.Id);
        Assert.Equal(4, acked!.ContentVersion);

        // Opened an older version of the memo, it was edited since: locked again.
        opened.Clear(); opened.Add((memo.Id, 3));
        cut.Render();
        Assert.True(cut.Find(".rb-ack").HasAttribute("disabled"));
    }

    [Fact]
    public void A3_ack_stays_locked_while_busy_and_the_ribbon_hides_when_no_memo_is_left()
    {
        using var ctx = Ctx();
        var memo = Memo("Jadwal libur");
        var cut = ctx.Render<NewsMemoRibbon>(p => p.Add(x => x.Items, [memo]).Add(x => x.Total, 1).Add(x => x.IsOpened, _ => true).Add(x => x.Busy, true));
        Assert.True(cut.Find(".rb-ack").HasAttribute("disabled"));

        cut.Render(p => p.Add(x => x.Items, []).Add(x => x.Total, 0));
        Assert.Empty(cut.FindAll(".nm-ribbon"));
    }

    [Fact]
    public void A3_next_memo_after_an_ack_starts_locked_until_it_is_opened_too()
    {
        using var ctx = Ctx();
        var a = Memo("First"); var b = Memo("Second");
        var opened = new HashSet<Guid> { a.Id };
        var cut = ctx.Render<NewsMemoRibbon>(p => p.Add(x => x.Items, [a, b]).Add(x => x.Total, 2).Add(x => x.IsOpened, m => opened.Contains(m.Id)));
        Assert.False(cut.Find(".rb-ack").HasAttribute("disabled"));
        // First memo acknowledged: the page drops it from the list.
        cut.Render(p => p.Add(x => x.Items, [b]).Add(x => x.Total, 1));
        Assert.Equal("Second", cut.Find(".rb-tx b").TextContent);
        Assert.True(cut.Find(".rb-ack").HasAttribute("disabled"));
    }

    [Fact]
    public void A3_phone_ribbon_wraps_actions_onto_a_second_row_and_carries_the_counter_in_the_kicker()
    {
        using var ctx = Ctx();
        var cut = ctx.Render<NewsMemoRibbon>(p => p.Add(x => x.Phone, true).Add(x => x.Items, [Memo("A"), Memo("B")]).Add(x => x.Total, 2).Add(x => x.IsOpened, _ => false));
        Assert.Contains("ph", cut.Find(".nm-ribbon").ClassList);
        Assert.Contains("1 of 2", cut.Find(".rb-k").TextContent);
        Assert.Empty(cut.FindAll(".rb-n"));
        var row = cut.Find(".rb-row");
        Assert.NotNull(row.QuerySelector(".rb-open")); Assert.NotNull(row.QuerySelector(".rb-ack"));
        Assert.True(row.QuerySelector(".rb-ack")!.HasAttribute("disabled"));
    }

    // ── Phone A1/A2 ──────────────────────────────────────────────────────────

    [Fact]
    public void Phone_hero_has_picture_unread_dot_summary_meta_and_all_news_rows_with_progressive_loading()
    {
        using var ctx = Ctx();
        var hero = Post("Hero story", pinned: true, read: false, views: 214, summary: "Short summary here");
        var row1 = Post("Row unread", read: false, minutesAgo: 5); var row2 = Post("Row read", minutesAgo: 6);
        var cut = ctx.Render<NewsPhone>(p => p.Add(x => x.Items, [row1, hero, row2]).Add(x => x.Total, 25).Add(x => x.Unread, 4).Add(x => x.HasMore, true).Add(x => x.LoadingMore, true));

        var h = cut.Find(".m-news-hero.v2");
        Assert.NotNull(h.QuerySelector(".m-news-pic"));
        Assert.Contains("Company news · Pinned", h.QuerySelector(".m-news-category")!.TextContent);
        Assert.NotNull(h.QuerySelector("b .m-news-unread"));
        Assert.Contains("Short summary here", h.QuerySelector(".m-news-sum")!.TextContent);
        Assert.Contains("Jane Smith", h.QuerySelector("small")!.TextContent); Assert.Contains("214 views", h.QuerySelector("small")!.TextContent);
        Assert.Equal("All news25 posts · 4 unread", cut.Find(".m-news-allh").TextContent.Trim());
        var rows = cut.FindAll(".m-news-row");
        Assert.Equal(2, rows.Count);
        Assert.Contains("unread", rows[0].ClassList); Assert.NotNull(rows[0].QuerySelector(".m-news-unread"));
        Assert.DoesNotContain("unread", rows[1].ClassList);
        Assert.Equal(2, cut.FindAll(".m-news-skel").Count);                         // skeletons while the next page loads
        Assert.DoesNotContain("SECRET-NIK", cut.Markup);
    }

    [Fact]
    public void Phone_never_features_a_condolence_and_hosts_the_ribbon_above_the_search()
    {
        using var ctx = Ctx();
        var sad = Post("Turut berduka", "condolence", pinned: true); var news = Post("Real story");
        var cut = ctx.Render<NewsPhone>(p => p.Add(x => x.Items, [sad, news])
            .Add(x => x.Ribbon, b => { b.OpenElement(0, "div"); b.AddAttribute(1, "class", "nm-ribbon ph"); b.CloseElement(); }));
        Assert.Contains("Real story", cut.Find(".m-news-hero").TextContent);
        Assert.Contains("Turut berduka", cut.Find(".m-news-row").TextContent);
        var markup = cut.Markup;
        Assert.True(markup.IndexOf("nm-ribbon", StringComparison.Ordinal) < markup.IndexOf("m-news-search", StringComparison.Ordinal));

        cut.Render(p => p.Add(x => x.Items, [sad]));
        Assert.Empty(cut.FindAll(".m-news-hero"));
        Assert.Single(cut.FindAll(".m-news-row"));
    }

    // ── Styles ───────────────────────────────────────────────────────────────

    [Fact]
    public void Styles_pin_the_mockup_rules_16x9_contain_ribbon_colours_and_the_retired_red_strip()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "IPop.Web"))) dir = Path.GetDirectoryName(dir);
        var css = File.ReadAllText(Path.Combine(dir!, "src/IPop.Web/wwwroot/css/v6/news-magazine.css")).Replace("\r\n", "\n");
        Assert.Contains("aspect-ratio: 16 / 9", css); Assert.Contains("object-fit: contain", css);
        Assert.Contains("background: #fff6d6", css); Assert.Contains(":root[data-theme=\"dark\"] .nm-ribbon", css);
        Assert.Contains(".nm-ribbon .rb-ack:disabled", css);
        Assert.DoesNotContain(".nm-ack-strip", css);
        var mobile = File.ReadAllText(Path.Combine(dir!, "src/IPop.Web/wwwroot/css/mobile/news.css"));
        Assert.Contains(".m-news-pic", mobile); Assert.DoesNotContain(".nm-ack-strip", mobile);
        var razor = File.ReadAllText(Path.Combine(dir!, "src/IPop.Web/Pages/News.razor"));
        Assert.DoesNotContain("nm-ack-strip", razor);
        Assert.True(razor.Split('\n').Length <= 800);
    }
}
