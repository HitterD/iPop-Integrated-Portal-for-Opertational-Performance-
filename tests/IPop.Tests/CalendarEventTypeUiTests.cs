using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using IPop.Web.Components.Admin;
using IPop.Web.Components.Calendar;
using IPop.Web.Components.Meetings;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// #206 in the Web app: the rail's "Event types" fold (closed by default), Admin types in New event's Kind picker, Cuti switching
/// All day on, colours and icons on chips (mine and a colleague's), and the Admin → Event types section on desktop and phone.
[Collection("AvatarPhotos")]
public class CalendarEventTypeUiTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly EventTypeDto Cuti = new(Guid.NewGuid(), "cuti", "Cuti", "palmtree", "#e8590c", true, true, true, true, 1, true, true);
    private static readonly EventTypeDto Sakit = new(Guid.NewGuid(), "sakit", "Sakit", "heart-pulse", "#e0315a", true, false, false, false, 2, true, true);
    private static readonly EventTypeDto Wfh = new(Guid.NewGuid(), "wfh", "WFH", "home", "#2f9e44", false, false, false, false, 4, true, true);
    private static readonly List<EventTypeDto> Types = [Cuti, Sakit, Wfh];

    private static BunitContext Context(HttpMessageHandler? api = null)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api ?? new Api(), disposeHandler: false) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        typeof(AuthState).GetProperty("Me")!.SetValue(auth, new DirectoryEmployeeDto("admin", "Admin", null, null, null, null, null, null, "", null, null, "on", ["Admin"]));
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddSingleton(new ConfirmService());
        ctx.Services.AddSingleton<PeopleLinks>();
        ctx.Services.AddScoped<OverlayStack>();
        return ctx;
    }

    private sealed class Api : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            var body = request.RequestUri!.AbsolutePath.StartsWith("/api/admin/calendar/event-types")
                ? JsonSerializer.Serialize(Types.Select(t => t with { EventCount = t.Slug == "cuti" ? 3 : 0 }), Web) : "[]";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    // ── Rail ──

    [Fact]
    public void Rail_event_types_are_folded_by_default_and_open_with_the_admin_types_and_the_key()
    {
        using var ctx = Context();
        var open = false;
        var cut = ctx.Render<CalendarMeetingLegend>(p => p.Add(c => c.Types, Types).Add(c => c.OnToggle, () => open = !open));
        var toggle = cut.Find(".cal-src-toggle");
        Assert.Equal("false", toggle.GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll(".cal-lg-row"));
        Assert.Empty(cut.FindAll(".cal-lg-key"));
        Assert.Equal("7", cut.Find(".cal-lg-ct").TextContent.Trim());
        toggle.Click();
        Assert.True(open);

        cut.Render(p => p.Add(c => c.Open, true));
        Assert.Equal("true", cut.Find(".cal-src-toggle").GetAttribute("aria-expanded"));
        var rows = cut.FindAll(".cal-lg-row");
        Assert.Equal(7, rows.Count);
        Assert.Equal("From Admin", cut.Find(".cal-lg-sub").TextContent.Trim());
        Assert.Contains("evt-cuti", rows[4].ClassList);
        Assert.Contains("All day · Busy", rows[4].TextContent);
        Assert.Contains("Free", rows[6].TextContent);
        Assert.NotNull(cut.Find(".cal-lg-key"));
    }

    [Fact]
    public void Rail_starts_with_the_fold_closed_and_the_css_keeps_it_from_scrolling_sideways()
    {
        Assert.False(new Calendar().typesOpen);
        var css = File.ReadAllText(Src("src/IPop.Web/wwwroot/css/v6/calendar-rail.css"));
        Assert.Contains(".cal-rail { overflow-x: hidden; gap: 22px; }", css);
        Assert.Contains(".cal-rail > *, .cal-rail-strip > * { min-width: 0; max-width: 100%; }", css);
        var phone = File.ReadAllText(Src("src/IPop.Web/wwwroot/css/mobile/calendar.css"));
        Assert.Contains(".cal-rail.m-open { overflow-x: hidden;", phone);
    }

    [Fact]
    public void Type_colour_classes_never_collide_with_a_stylesheet_class()
    {
        // A slug becomes "evt-{slug}"; no stylesheet may define an .evt-* rule, or a type named like it would pick it up
        // (the first version used "et-", which Admin → Event types' own .et-row/.et-name/… already used).
        Assert.Equal("evt-row", CalendarEventTypeUi.Css("row"));
        var css = System.IO.Directory.GetFiles(Src("src/IPop.Web/wwwroot/css"), "*.css", SearchOption.AllDirectories)
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"\.evt-[a-z0-9]")).ToList();
        Assert.Empty(css);
    }

    private static string Src(string rel)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !System.IO.Directory.Exists(Path.Combine(dir, "src", "IPop.Web"))) dir = Path.GetDirectoryName(dir);
        return Path.Combine(dir!, rel);
    }

    // ── New event ──

    [Fact]
    public void Kind_picker_lists_admin_types_under_the_standard_tiles_and_shows_the_Cuti_banner()
    {
        using var ctx = Context();
        var picked = new List<Guid>();
        var cut = ctx.Render<MeetingKindPicker>(p => p.Add(c => c.Kind, "").Add(c => c.Types, Types)
            .Add(c => c.Start, DateTime.UtcNow).Add(c => c.End, DateTime.UtcNow.AddHours(1)).Add(c => c.CustomTypeIdChanged, id => picked.Add(id)));
        Assert.Equal("From Admin · Event types", cut.Find(".mkp-sub").TextContent.Trim());
        var custom = cut.FindAll(".mkp-ktiles.custom .mkp-ktile");
        Assert.Equal(["Cuti", "Sakit", "WFH"], custom.Select(t => t.QuerySelector("b")!.TextContent.Trim()));
        Assert.Equal(["All day · Busy", "Busy", "Free"], custom.Select(t => t.QuerySelector(".mkp-ks")!.TextContent.Trim()));
        Assert.Contains("evt-cuti", custom[0].QuerySelector(".mk-kt")!.ClassList);
        custom[0].Click();
        Assert.Equal([Cuti.Id], picked);
        Assert.Empty(cut.FindAll(".mkp-kinfo"));

        cut.Render(p => p.Add(c => c.CustomTypeId, Cuti.Id));
        // The standard Event tile is no longer the checked one; Cuti is, with its banner.
        Assert.Equal("false", cut.FindAll(".mkp-ktiles:not(.custom) .mkp-ktile")[0].GetAttribute("aria-checked"));
        Assert.Equal("true", cut.FindAll(".mkp-ktiles.custom .mkp-ktile")[0].GetAttribute("aria-checked"));
        var banner = cut.Find(".mkp-kinfo.ktype").TextContent;
        Assert.Contains("All day automatically", banner);
        Assert.Contains("Colleagues see “Cuti”", banner);
        Assert.Contains("Chat status switches to “On leave”", banner);
        Assert.Contains("Find a time skips these dates", banner);
        Assert.Contains("Private events still show as Busy.", banner);
        cut.Render(p => p.Add(c => c.CustomTypeId, Sakit.Id));
        Assert.DoesNotContain("Private events", cut.Find(".mkp-kinfo.ktype").TextContent);   // Sakit never shows its label anyway
    }

    [Fact]
    public void Picking_Cuti_turns_All_day_on_and_drops_people_and_a_group_and_a_standard_kind_clears_it()
    {
        var page = new Calendar { };
        page.eventTypes = Types;
        page.form = new Calendar.EventForm { Kind = MeetingKinds.Voice, RoomIdText = Guid.NewGuid().ToString(), Reminder = 15,
            People = [new MemberSearchRow("NIK2", "Rina", null, null)] };
        page.SetFormCustomType(Cuti.Id);
        Assert.Equal(("", true, Cuti.Id), (page.form.Kind, page.form.AllDay, page.form.CustomTypeId));
        Assert.Empty(page.form.People);
        Assert.Equal("", page.form.RoomIdText);
        Assert.Equal(0, page.form.Reminder);
        Assert.Equal("Cuti", page.FormType!.Name);

        page.form.AllDay = false;
        page.SetFormCustomType(Sakit.Id);
        Assert.False(page.form.AllDay);                                   // Sakit does not force All day

        page.SetFormKind(MeetingKinds.InPerson);
        Assert.Null(page.form.CustomTypeId);
        Assert.Null(page.FormType);
    }

    [Fact]
    public void Chips_take_the_type_colour_and_icon_and_the_page_defines_each_colour_once()
    {
        var mine = new Calendar.FeedItem("event:1", "personal", "event", "Family trip", DateTime.UtcNow, DateTime.UtcNow.AddDays(1), true, null, null,
            Guid.NewGuid(), null, null, true, null, null, Type: new EventTypeTag("cuti", "Cuti", "palmtree", "#e8590c"));
        Assert.Equal("mk-ev evtype evt-cuti", CalendarKinds.ItemClass(mine));
        Assert.Equal("palmtree", CalendarKinds.ItemIcon(mine));
        var css = CalendarEventTypeUi.StyleSheet([("cuti", "#e8590c"), ("cuti", "#e8590c"), ("bad slug", "#000000"), ("x", "red")]);
        Assert.Equal(".evt-cuti{--a:color-mix(in srgb,#e8590c 55%,#fff);--b:#e8590c;--kind:#e8590c}", css);

        var page = new Calendar();
        var colleague = page.ToFeedItem(new Calendar.PersonBusy("NIK2", "event:9", DateTime.UtcNow, DateTime.UtcNow.AddDays(1), true, false, "busy", null, null, null,
            new EventTypeTag("cuti", "Cuti", "palmtree", "#e8590c")));
        Assert.Equal("Cuti", colleague.Title);
        Assert.Contains("evtype-other", page.OtherClass(colleague));
        Assert.DoesNotContain(" busy", page.OtherClass(colleague));
        var busy = page.ToFeedItem(new Calendar.PersonBusy("NIK2", "event:8", DateTime.UtcNow, DateTime.UtcNow.AddHours(1), false, false, "busy", null, null, null));
        Assert.Equal("Busy", busy.Title);
        Assert.Contains("busy", page.OtherClass(busy));
    }

    [Fact]
    public void Person_header_says_on_leave_and_the_return_date()
    {
        var p = new Calendar.PersonInfo("NIK2", "Rina", null, null, null, "", false, false, null, null, default,
            new Calendar.PersonLeave("Cuti", "palmtree", "#e8590c", new DateOnly(2026, 12, 16), new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 21)));
        Assert.Equal("On leave today · back Mon 21 Dec", new Calendar().FreeLine(p));
    }

    // ── Admin ──

    [Fact]
    public void Admin_lists_the_types_with_what_they_do_and_built_ins_cannot_be_removed()
    {
        using var ctx = Context();
        var cut = ctx.Render<AdminEventTypes>();
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll(".et-grid.adm-grid-row").Count));
        var rows = cut.FindAll(".et-grid.adm-grid-row");
        Assert.Contains("Cuti", rows[0].TextContent);
        Assert.Contains("Built-in · All day · 3 events", rows[0].TextContent);
        Assert.Contains("Counts as Busy", rows[0].TextContent);
        Assert.Contains("On leave", rows[0].TextContent);
        Assert.Contains("Label hidden", rows[1].TextContent);
        Assert.Contains("Shown as Free", rows[2].TextContent);
        Assert.Empty(cut.FindAll("button[aria-label='Remove Cuti']"));
        Assert.Equal(3, cut.FindAll("button[aria-label^='Disable']").Count);
    }

    [Fact]
    public void Admin_form_has_nine_icons_eight_colours_and_a_live_preview()
    {
        using var ctx = Context();
        var cut = ctx.Render<AdminEventTypes>();
        cut.Find(".adm-et-add").Click();
        Assert.Equal(9, cut.FindAll(".et-ic").Count);
        Assert.Equal(8, cut.FindAll(".et-swc").Count);
        cut.Find("#et-name").Input("Training");
        cut.Find("button[aria-label='graduation-cap']").Click();
        cut.Find("button[aria-label='Auto all-day']").Click();
        Assert.Contains("Training", cut.Find(".et-prev").TextContent);
        Assert.Contains("All day · Busy", cut.Find(".et-prev").TextContent);
        Assert.Equal("true", cut.Find("button[aria-label='graduation-cap']").GetAttribute("aria-checked"));
    }

    [Fact]
    public void Event_types_is_a_Communication_section_on_desktop_and_phone()
    {
        var s = Assert.Single(AdminSections.All, x => x.Slug == "calendar-types");
        Assert.Equal(("Communication", "Event types", "tags", "Custom calendar event types like Cuti, Sakit, WFH"), (s.Group, s.Label, s.Icon, s.Hint));
        Assert.Null(s.Permission);                                           // Admin only
        Assert.DoesNotContain("calendar-types", AdminSections.Visible(false, _ => true).Select(x => x.Slug));

        using var ctx = Context();
        var home = ctx.Render<IPop.Web.Components.Phone.Admin.AdminHomePhone>(p => p.Add(x => x.IsAdmin, true));
        Assert.Equal("/admin/calendar-types", home.Find("a[href='/admin/calendar-types']").GetAttribute("href"));

        var api = new Api();
        using var ctx2 = Context(api);
        var ro = ctx2.Render<IPop.Web.Components.Phone.Admin.AdminReadOnlyPhone>(p => p.Add(x => x.Section, "calendar-types").Add(x => x.Title, "Event types"));
        ro.WaitForAssertion(() => Assert.Contains("All day · Busy · Colleagues see Cuti · On leave", ro.Markup));
        Assert.Contains(api.Calls, c => c == "GET /api/admin/calendar/event-types/");
    }
}
