using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using IPop.Application.Mail;
using IPop.Web.Components.Mail;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The composer side of official tags: what the Tag menu says, and what really goes out as officialTagIds.
[Collection("AvatarPhotos")]
public sealed class MailOfficialTagUiTests
{
    private static MailTagDto Official(string name, int order, Guid? id = null) => new(id ?? Guid.NewGuid(), name, "#3a86c8", $"{name} meaning", true, order);
    private static readonly MailTagDto Kpi = Official("KPI", 10, MailOfficialTags.Kpi), Sign = Official("SIGN", 20, MailOfficialTags.Sign),
        Info = Official("INFO", 30, MailOfficialTags.Info), Urgent = Official("URGENT", 40, MailOfficialTags.Urgent), Finance = Official("FINANCE", 50);
    private static readonly MailTagDto Team = new(Guid.NewGuid(), "Team", "#d19a2a", null, false, 100);

    private sealed class Api : HttpMessageHandler
    {
        public readonly List<string> Drafts = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path == "/api/mail/tags")
                return Ok(new MailTagListDto([Kpi, Sign, Info, Urgent, Finance], [Team], new Dictionary<Guid, int>()));
            if (!path.StartsWith("/api/mail/drafts")) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var body = await r.Content!.ReadAsStringAsync(ct);
            lock (Drafts) Drafts.Add(body);
            return Ok(new { success = true, mailId = Guid.NewGuid() });
        }
        private static HttpResponseMessage Ok(object o) => new(HttpStatusCode.OK) { Content = JsonContent.Create(o) };
    }

    private static async Task<(BunitContext Ctx, IRenderedComponent<MailComposer> Cut, Api Api, MailTagService Tags)> Open(bool load = true)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var api = new Api();
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        var tags = new MailTagService(auth);
        if (load) await tags.LoadAsync();
        ctx.Services.AddSingleton(new PhoneState(ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(tags);
        ctx.Services.AddSingleton(new MailService(auth, http));
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddSingleton(new ConfirmService());
        ctx.Services.AddScoped<OverlayStack>();
        ctx.Services.AddScoped<PhotoViewerState>();
        return (ctx, ctx.Render<MailComposer>(p => p.Add(c => c.IsOpen, true)), api, tags);
    }

    private static MailDetail Draft(string subject, params Guid[] official) => new(
        Guid.NewGuid(), Guid.NewGuid(), "Me", "", subject, "<p>x</p>", true, null, null, null, null, 1, false, true, "draft", null, null, [], [], [])
    { OfficialTagIds = official };

    private static async Task<(string Subject, Guid[] Tags)> Saved(IRenderedComponent<MailComposer> cut, Api api)
    {
        await cut.InvokeAsync(() => { cut.Instance.MarkDirty(); cut.Instance.Close(); });
        cut.WaitForAssertion(() => Assert.NotEmpty(api.Drafts));
        using var doc = JsonDocument.Parse(api.Drafts[^1]);
        return (doc.RootElement.GetProperty("subject").GetString()!, [.. doc.RootElement.GetProperty("officialTagIds").EnumerateArray().Select(e => e.GetGuid())]);
    }

    private static string Subject(IRenderedComponent<MailComposer> cut) => cut.Find("input.subject-input").GetAttribute("value")!;
    private static string[] Chips(IRenderedComponent<MailComposer> cut) => cut.FindAll(".mc-subj-in .mtag").Select(e => e.TextContent.Trim()).ToArray();
    private static Task Pick(IRenderedComponent<MailComposer> cut, string name)
        => cut.FindAll(".mc-tagpop-it").First(b => b.QuerySelector(".mtag")!.TextContent == name).ClickAsync(new());

    /// The effect texts follow the switch, so turning it on needs no change here.
    private static string? IfLive(string text) => MailTagEffect.Live ? text : null;

    [Fact]
    public void The_effect_texts_are_ready_for_the_switch()
    {
        Assert.Equal("Shows a normal pop-up", MailTagEffect.Of(Kpi)!.Text);
        Assert.Equal("Notifies, and stays in Needs action until marked Done", MailTagEffect.Of(Sign)!.Text);
        Assert.Equal("Goes to the list only, no pop-up", MailTagEffect.Of(Info)!.Text);
        Assert.Equal("Notifies, and stays in Needs action until replied to or marked Done", MailTagEffect.Of(Urgent)!.Text);
    }

    [Fact]
    public async Task The_menu_keeps_the_meanings_and_promises_an_effect_only_when_the_switch_is_on()
    {
        var (ctx, cut, _, _) = await Open();
        using var _c = ctx;
        await cut.Find(".mc-tagbtn").ClickAsync(new());
        string? Effect(string name) => cut.FindAll(".mc-tagpop-it").First(b => b.QuerySelector(".mtag")!.TextContent == name).QuerySelector("em")?.TextContent;
        foreach (var name in new[] { "KPI", "SIGN", "INFO", "URGENT" }) Assert.Contains($"{name} meaning", cut.Find(".mc-tagpop").TextContent);
        Assert.Equal(IfLive("Shows a normal pop-up"), Effect("KPI"));
        Assert.Equal(IfLive("Notifies, and stays in Needs action until marked Done"), Effect("SIGN"));
        Assert.Equal(IfLive("Goes to the list only, no pop-up"), Effect("INFO"));
        Assert.Equal(IfLive("Notifies, and stays in Needs action until replied to or marked Done"), Effect("URGENT"));
        Assert.Null(Effect("FINANCE"));                                 // an official tag Admin added has no set effect
        Assert.Null(Effect("Team"));
        Assert.Equal(MailTagEffect.Live, cut.Find(".mc-tagpop").TextContent.Contains("no effect on notifications"));
    }

    [Fact]
    public async Task The_line_under_the_subject_follows_the_strongest_tag_and_goes_away_with_it()
    {
        var (ctx, cut, api, _) = await Open();
        using var _c = ctx;
        Assert.Empty(cut.FindAll(".mc-eff"));
        await cut.Find(".mc-tagbtn").ClickAsync(new());
        await Pick(cut, "Team");
        Assert.Empty(cut.FindAll(".mc-eff"));
        string? Line() => cut.FindAll(".mc-eff").SingleOrDefault()?.TextContent.Trim();
        await Pick(cut, "INFO");
        Assert.Equal(IfLive("Goes to the list only, no pop-up"), Line());
        await Pick(cut, "URGENT");
        Assert.Equal(IfLive("Notifies, and stays in Needs action until replied to or marked Done"), Line());
        await Pick(cut, "SIGN");                                        // a reply does not end SIGN
        Assert.Equal(IfLive("Notifies, and stays in Needs action until marked Done"), Line());
        await Pick(cut, "SIGN");
        await Pick(cut, "URGENT");
        Assert.Equal(IfLive("Goes to the list only, no pop-up"), Line());
        await cut.Find("input.subject-input").InputAsync(new() { Value = "x" });
        var (subject, tags) = await Saved(cut, api);
        Assert.Equal("[Team][INFO] x", subject);
        Assert.Equal([Info.Id], tags);                                  // the personal tag is not an official one
    }

    [Fact]
    public async Task Typing_a_tag_is_only_text_even_after_the_tag_list_is_refreshed()
    {
        var (ctx, cut, api, svc) = await Open();
        using var _c = ctx;
        await cut.Find("input.subject-input").InputAsync(new() { Value = "[URGENT] boiler" });
        await cut.InvokeAsync(() => svc.LoadAsync());
        Assert.Empty(Chips(cut));
        Assert.Empty(cut.FindAll(".mc-eff"));
        var (subject, tags) = await Saved(cut, api);
        Assert.Equal("[URGENT] boiler", subject);
        Assert.Empty(tags);
    }

    [Fact]
    public async Task Picking_a_tag_that_was_already_typed_replaces_the_typed_one()
    {
        var (ctx, cut, api, _) = await Open();
        using var _c = ctx;
        await cut.Find("input.subject-input").InputAsync(new() { Value = "[urgent] boiler" });
        await cut.Find(".mc-tagbtn").ClickAsync(new());
        await Pick(cut, "URGENT");
        Assert.Equal("boiler", Subject(cut));
        var (subject, tags) = await Saved(cut, api);
        Assert.Equal(("[URGENT] boiler", Urgent.Id), (subject, Assert.Single(tags)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]                                                 // the draft opens before the tag list has arrived
    public async Task A_reopened_draft_shows_picked_tags_as_chips_and_typed_ones_as_text(bool loaded)
    {
        var (ctx, cut, api, svc) = await Open(loaded);
        using var _c = ctx;
        await cut.InvokeAsync(() => cut.Instance.OpenDraft(Draft("[KPI][Team] [URGENT] x", Kpi.Id)));
        if (!loaded) await cut.InvokeAsync(() => svc.LoadAsync());
        cut.WaitForAssertion(() => Assert.Equal(["KPI", "Team"], Chips(cut)));
        Assert.Equal("[URGENT] x", Subject(cut));
        var (subject, tags) = await Saved(cut, api);
        Assert.Equal("[KPI][Team] [URGENT] x", subject);
        Assert.Equal([Kpi.Id], tags);
    }

    [Fact]
    public async Task The_next_message_starts_without_the_tags_of_the_previous_one()
    {
        var (ctx, cut, _, _) = await Open();
        using var _c = ctx;
        await cut.InvokeAsync(() => cut.Instance.OpenDraft(Draft("[KPI] x", Kpi.Id)));
        await cut.InvokeAsync(() => cut.Instance.OpenNew(initialSubject: "[KPI] y"));
        Assert.Empty(Chips(cut));
        Assert.Equal("[KPI] y", Subject(cut));
    }

    [Fact]
    public void Reply_and_forward_subjects_leave_URGENT_behind_and_keep_the_rest()
    {
        Assert.Equal("Re: [KPI] x", MailAddressing.ReplySubject("[URGENT][KPI] x"));
        Assert.Equal("Re: x", MailAddressing.ReplySubject("Re: [URGENT] x"));
        Assert.Equal("Fwd: [SIGN] x", MailAddressing.ForwardSubject("[SIGN][URGENT] x"));
        Assert.Equal("Fwd: x", MailAddressing.ForwardSubject("Fwd: x"));
    }
}
