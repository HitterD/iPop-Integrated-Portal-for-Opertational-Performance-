using Bunit;
using IPop.Web.Components.Phone.Dashboard;
using IPop.Web.Components;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
namespace IPop.Tests;
// AvatarPhotos is a static cache, so tests touching it must not run in parallel with the other users of it.
[Collection("AvatarPhotos")]
public class PhoneDashboardTests
{
    [Fact]
    public void Dashboard_has_real_widgets_and_pencil_reorder_without_publish_permission_leak()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        IReadOnlyList<string>? saved = null;
        var cut = ctx.Render<DashboardPhone>(p => p.Add(x => x.Name, "Jane").Add(x => x.MailUnread, 3).Add(x => x.ChatUnread, 2)
            .Add(x => x.OnOrder, value => saved = value)
            .Add(x => x.Agenda, new[] { new DashboardPhone.AgendaItem("10:00", "Planning", "Room 2", "/calendar", "meeting", false) })
            .Add(x => x.News, new[] { new DashboardPhone.Item("Company news", "Today", "/news") }));
        Assert.Equal(4, cut.FindAll(".m-dashboard-counter").Count);
        Assert.Contains("Planning", cut.Markup); Assert.Contains("Company news", cut.Markup);
        Assert.Empty(cut.FindAll("a[href='/news?new=1']"));
        cut.Find("button[aria-label='Edit widgets']").Click();
        cut.Find("button[aria-label='Move next up']").Click();
        Assert.Equal("next", saved?[0]);
    }

    [Fact]
    public void Publisher_keeps_new_post_and_saved_order_is_respected()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = ctx.Render<DashboardPhone>(p => p.Add(x => x.CanPostNews, true).Add(x => x.Order, new[] { "news", "agenda", "counters", "next" }));
        Assert.NotNull(cut.Find("a[href='/news?new=1']"));
        Assert.Equal("news", cut.Find("[data-widget]").GetAttribute("data-widget"));
    }

    [Fact]
    public void V2_shows_hero_summary_next_meeting_join_late_badge_and_attention_actions()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        int? opened = null, completed = null;
        var cut = ctx.Render<DashboardPhone>(p => p.Add(x => x.Name, "Bagas").Add(x => x.SummaryText, "2 meetings today")
            .Add(x => x.NextTitle, "Weekly ICT sync").Add(x => x.NextTime, "10:00").Add(x => x.NextJoinable, true).Add(x => x.NextUrl, "/calls?room=x")
            .Add(x => x.OpenTasks, 8).Add(x => x.OverdueTasks, 2)
            .Add(x => x.Attention, new[] { 
                new DashboardPhone.AttentionItem(0, "missed-call-1", "m-call", "phone-missed", "Missed call from Ani", "Today, 08:12", "Call back", "/calls", Direct: true),
                new DashboardPhone.AttentionItem(1, "ticket-1", "m-tickets", "life-buoy", "Printer", "ICT marked it fixed", "Confirm", "/tickets/1", Direct: true, ExternalUrl: "https://idesk.test/t/1"),
                new DashboardPhone.AttentionItem(2, "ack-1", "m-memo", "megaphone", "Holiday schedule", "HR", "Read", "/news?post=1"),
                new DashboardPhone.AttentionItem(3, "note-1", "m-notes", "at-sign", "A mention in Notes", "Notes", "Open", "/notes") })
            .Add(x => x.Tasks, new[] { new DashboardPhone.TaskItem(0, "Upload evidence", "Software sprint", "/projects/1", "Today", true) })
            .Add(x => x.Projects, new[] { new DashboardPhone.ProjectItem("Software sprint", "17 of 25 done", "/projects/1", 68) })
            .Add(x => x.OnAttention, i => opened = i).Add(x => x.OnCompleteTask, i => completed = i));
        Assert.Contains("Good morning, Bagas", cut.Find(".m-dash-hero").TextContent.Replace("Good afternoon", "Good morning").Replace("Good evening", "Good morning"));
        Assert.Contains("2 meetings today", cut.Find(".m-dash-hero").TextContent);
        Assert.Equal("Join", cut.Find(".m-dash-join").TextContent.Trim());
        Assert.Equal("/calls?room=x", cut.Find(".m-dash-join").GetAttribute("href"));
        Assert.Contains("2 late", cut.Markup);
        Assert.Equal("68%", cut.Find(".m-dash-ring").GetAttribute("data-p"));
        // Three rows, the rest behind "Show 1 more". A ticket is confirmed in iDesk; what can't be done here opens its page.
        Assert.Equal(3, cut.FindAll(".mx-att").Count);
        cut.Find("button.mx-do").Click();
        Assert.Equal(0, opened);
        Assert.Equal("https://idesk.test/t/1", cut.Find("a.mx-do[target='_blank']").GetAttribute("href"));
        Assert.Equal("/news?post=1", cut.Find("a.mx-do.soft").GetAttribute("href"));
        cut.Find(".mx-all").Click();
        Assert.Equal(4, cut.FindAll(".mx-att").Count);
        cut.Find("button[aria-label='Complete Upload evidence']").Click();
        Assert.Equal(0, completed);
    }

    [Fact]
    public void Clear_day_offers_schedule_instead_of_an_empty_meeting()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = ctx.Render<DashboardPhone>(p => p.Add(x => x.Name, "Jane"));
        Assert.Contains("Your day is clear", cut.Markup);
        Assert.Equal("/calendar?new=1", cut.Find(".mx-slim a[href^='/calendar']").GetAttribute("href"));
        Assert.Contains("All caught up", cut.Markup);
        Assert.Contains("No open tasks", cut.Markup);
    }

    [Fact]
    public void Clear_day_is_one_row_that_names_the_next_meeting_of_a_later_day()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = ctx.Render<DashboardPhone>(p => p.Add(x => x.DayClear, true)
            .Add(x => x.NextTitle, "Briefing").Add(x => x.NextWhen, "Mon 4 Jan").Add(x => x.NextTime, "07:00"));
        Assert.Contains("Next: Mon 4 Jan, 07:00", cut.Find("[data-widget='next']").TextContent);
        Assert.Empty(cut.FindAll(".m-dashboard-next"));
    }

    [Fact]
    public void Needs_you_is_first_by_default_and_a_saved_order_is_untouched()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        string[] Order(params string[] saved) => ctx.Render<DashboardPhone>(p => p.Add(x => x.Order, saved))
            .FindAll("[data-widget]").Select(e => e.GetAttribute("data-widget")!).ToArray();
        Assert.Equal(["attention", "next", "counters", "tasks", "messages", "projects", "news", "team"], Order());
        string[] mine = ["next", "counters", "attention", "tasks", "messages", "projects", "news", "team"];
        Assert.Equal(mine, Order(mine));
        Assert.Equal(["next", "counters", "news", "attention", "tasks", "messages", "projects", "team"], Order("next", "counters", "news"));
    }

    [Theory]
    [InlineData("Arif Wibisono", "Arif")]
    [InlineData("M. Rizal", "M. Rizal")]
    [InlineData("there", "there")]
    public void Greeting_uses_the_first_name(string name, string shown)
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        Assert.EndsWith(", " + shown, ctx.Render<DashboardPhone>(p => p.Add(x => x.Name, name)).Find(".m-dash-hero h2").TextContent);
    }

    private static IPop.Web.Pages.Dashboard.DashboardDto Payload(params (string Kind, string Title, Guid? Ref)[] rows) => new("Me",
        new(0, 0, 0, 0, 0, 0, null, null, null, 0, 0), [],
        IPop.Web.Pages.Dashboard.WithKeys(rows.Select(r => new IPop.Web.Pages.Dashboard.AttentionDto(r.Kind, r.Title, "Today, 08:12", "Call back", "/calls", RefId: r.Ref))),
        [], [], [], [], [], 0, [], [], [], false);

    [Fact]
    public void Attention_keys_are_unique_even_for_look_alike_rows_without_a_ref_id()
    {
        // A payload stored before RefId existed: two missed calls from one person in the same minute (Blazor throws on equal keys).
        var same = Guid.NewGuid();
        var keys = Payload(("missed-call", "Missed call from Ani", null), ("missed-call", "Missed call from Ani", null), ("missed-call", "Missed call from Ani", null),
            ("mention", "Ani mentioned you", same), ("mention", "Ani mentioned you", same)).Attention.Select(a => a.Key).ToList();
        Assert.Equal(5, keys.Distinct().Count());
        // Completing a task finds its overdue row by this key.
        Assert.Equal($"overdue-{same:N}", Payload(("overdue", "Late", same)).Attention[0].Key);
    }

    [Fact]
    public void Any_change_of_rows_or_order_counts_as_moving_but_new_text_does_not()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var shown = Payload(("missed-call", "A", a), ("missed-call", "B", b));
        bool Moves(IPop.Web.Pages.Dashboard.DashboardDto next) => IPop.Web.Pages.Dashboard.Moves("att", shown, next);
        Assert.True(Moves(Payload(("missed-call", "B", b))));                                  // gone
        Assert.True(Moves(Payload(("missed-call", "B", b), ("missed-call", "A", a))));         // reordered
        Assert.True(Moves(Payload(("missed-call", "A", a), ("missed-call", "B", b), ("ack", "C", null)))); // added
        Assert.False(Moves(Payload(("missed-call", "A, renamed", a), ("missed-call", "B", b))));
    }

    [Fact]
    public void Live_reads_are_spread_over_4_seconds_also_after_the_gap()
    {
        TimeSpan Delay(int reads, double since, double random) => IPop.Web.Pages.Dashboard.LiveDelay(reads, TimeSpan.FromSeconds(since), random);
        Assert.Equal((2d, 6d), (Delay(0, 60, 0).TotalSeconds, Delay(0, 60, 1).TotalSeconds));
        Assert.Equal((4d, 8d), (Delay(0, 1, 0).TotalSeconds, Delay(0, 1, 1).TotalSeconds));
        Assert.Equal((17d, 21d), (Delay(4, 0, 0).TotalSeconds, Delay(4, 0, 1).TotalSeconds));
    }

    [Fact]
    public void Live_reads_slow_down_when_badges_keep_changing()
    {
        Assert.Equal(TimeSpan.FromSeconds(3), IPop.Web.Pages.Dashboard.LiveGap(0));
        Assert.Equal(TimeSpan.FromSeconds(15), IPop.Web.Pages.Dashboard.LiveGap(4));
    }

    [Fact]
    public void Phone_avatars_are_keyed_by_user_id_for_messages_and_team()
    {
        var chatter = Guid.NewGuid(); var teammate = Guid.NewGuid();
        AvatarPhotos.Set(new Uri("http://api.test/"), new Dictionary<string, string> { [AvatarPhotos.Key(chatter)] = "chat-photo", [AvatarPhotos.Key(teammate)] = "team-photo" });
        try
        {
            using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
            ctx.Services.AddScoped<PhotoViewerState>();
            var cut = ctx.Render<DashboardPhone>(p => p.Add(x => x.Name, "Jane").Add(x => x.OnlineCount, 1)
                .Add(x => x.Order, new[] { "messages", "team" })
                .Add(x => x.Chats, new[] { new DashboardPhone.ChatItem("Bob Peer", "Hi", "/chat/1", chatter, 0) })
                .Add(x => x.Team, new[] { new DashboardPhone.PersonItem("Ani Peer", teammate) }));

            Assert.Contains("api/photos/chat-photo", cut.Find(".m-dash-chat .pav").GetAttribute("style"));
            Assert.Contains("api/photos/team-photo", cut.Find(".m-dash-team .pav").GetAttribute("style"));
        }
        finally { AvatarPhotos.Clear(); }
    }

    [Fact]
    public void Dashboard_page_uses_user_ids_for_avatars_presence_and_call_back_and_never_NIK()
    {
        var razor = File.ReadAllText(Path.Combine(Web, "Pages", "Dashboard.razor"));
        var phone = File.ReadAllText(Path.Combine(Web, "Components", "Phone", "Dashboard", "DashboardPhone.razor"));
        foreach (var source in new[] { razor, phone })
        {
            Assert.DoesNotContain("Nik=", source);
            Assert.DoesNotContain("PeerNik", source);
            Assert.DoesNotContain("PLinks.Nik", source);
            Assert.DoesNotContain("AvatarPhotos.Url(\"", source);
        }
        Assert.DoesNotContain("Auth.PresenceChanged ", razor);
        // Subscribed once and released in Dispose.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(razor, @"Auth\.PresenceChangedById \+= OnPresenceChanged"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(razor, @"Auth\.PresenceChangedById -= OnPresenceChanged"));
        Assert.True(razor.IndexOf("public void Dispose()", StringComparison.Ordinal) < razor.IndexOf("Auth.PresenceChangedById -=", StringComparison.Ordinal));
    }

    [Fact]
    public void Team_online_presence_is_patched_by_user_id()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        var online = new List<IPop.Web.Pages.Dashboard.PersonDto> { new(a, "Ani", "on"), new(b, "Bob", "away") };

        Assert.Equal(IPop.Web.Pages.Dashboard.OnlineChange.Patched, IPop.Web.Pages.Dashboard.ApplyPresence(online, b, "busy"));
        Assert.Equal("busy", online[1].Status);
        Assert.Equal("on", online[0].Status);
        Assert.Equal(IPop.Web.Pages.Dashboard.OnlineChange.None, IPop.Web.Pages.Dashboard.ApplyPresence(online, b, "busy"));
        Assert.Equal(IPop.Web.Pages.Dashboard.OnlineChange.Reload, IPop.Web.Pages.Dashboard.ApplyPresence(online, b, "off"));   // someone listed leaving
        Assert.Equal(IPop.Web.Pages.Dashboard.OnlineChange.Reload, IPop.Web.Pages.Dashboard.ApplyPresence(online, Guid.NewGuid(), "on")); // someone new arriving
        Assert.Equal(IPop.Web.Pages.Dashboard.OnlineChange.None, IPop.Web.Pages.Dashboard.ApplyPresence(online, Guid.NewGuid(), "off")); // not shown, went away
    }

    private static readonly string Web = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "IPop.Web"));
}
