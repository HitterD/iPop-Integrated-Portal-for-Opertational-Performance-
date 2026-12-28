using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Application.Tickets;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The two-column ticket detail: replying from the web, "Try again" without double messages, finished tickets.
public class TicketDetailUiTests
{
    private static readonly Guid Id = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly DateTime T0 = new(2026, 10, 3, 1, 0, 0, DateTimeKind.Utc);

    private static TicketDetailDto Detail(string status = "IN_PROGRESS", string? date = null, string? time = null,
        TicketVisitDto? visit = null, IReadOnlyList<TicketEventDto>? events = null, DateTime? updatedAt = null) =>
        new(Id, "041026-INS-0001", null, "IPOP", status, "MEDIUM", "it-support", "IT Support", "NETWORK", "Wifi mati",
            "Sejak pagi.", null, null, null, date is null ? null : "PRINTER", date, time, null, null, T0, updatedAt ?? T0,
            null, null, "https://idesk.example/t/1", null, [], events ?? [], visit);

    private static TicketMessageDto Mine(string id, string text, DateTime? at = null) => new(id, null, true, text, [], at ?? DateTime.UtcNow);

    /// Fake /api/tickets: one ticket, a chat the test can change, and every reply that was POSTed.
    private sealed class Api : HttpMessageHandler
    {
        public TicketDetailDto Ticket = Detail();
        public List<TicketMessageDto> Chat = [];
        public bool Offline;
        public HttpStatusCode ReplyStatus = HttpStatusCode.OK;
        public string? ReplyError;
        public List<string> Posted { get; } = [];
        public List<string> Keys { get; } = [];   // the clientRequestId of each posted reply

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/reply"))
            {
                var body = (await req.Content!.ReadFromJsonAsync<Dictionary<string, string>>(ct))!;
                Posted.Add(body["content"]);
                Keys.Add(body.GetValueOrDefault("clientRequestId", ""));
                if (ReplyStatus == HttpStatusCode.OK) return Json(new { ok = true });
                return new HttpResponseMessage(ReplyStatus) { Content = JsonContent.Create(new { code = ReplyStatus == HttpStatusCode.BadRequest ? "rejected" : "unreachable", message = ReplyError }) };
            }
            if (path.EndsWith("/messages")) return Json(new TicketMessagesDto(Offline ? [] : Chat.ToList(), 0, null, Offline, null));
            if (path.EndsWith(Id.ToString())) return Json(Ticket);
            return Json(new TicketListDto([], DateTime.UtcNow, false, false));
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }

    private static (BunitContext, IRenderedComponent<IPop.Web.Pages.Tickets>, Api) Open(Action<Api>? arrange = null, bool phone = false, Action<BunitJSInterop>? js = null)
    {
        var api = new Api();
        arrange?.Invoke(api);
        var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        js?.Invoke(ctx.JSInterop);
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        typeof(AuthState).GetProperty(nameof(AuthState.Me))!.SetValue(auth, new DirectoryEmployeeDto("U1", "Jane Smith", null, null, null, null, null, null, "jane@example.test", null, null, "on"));
        ctx.Services.AddSingleton(auth); ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton<TicketApi>(); ctx.Services.AddSingleton<PageCache>();
        ctx.Services.AddSingleton<BadgeState>(); ctx.Services.AddSingleton<PeopleLinks>(); ctx.Services.AddSingleton<CalendarLinks>();
        var toasts = new ToastService();
        ctx.Services.AddSingleton(toasts); ctx.Services.AddSingleton<ConfirmService>(); ctx.Services.AddSingleton<OverlayStack>();
        ctx.Services.AddSingleton(new NotificationState(auth, http, toasts, ctx.JSInterop.JSRuntime));
        var state = new PhoneState(ctx.JSInterop.JSRuntime); state.OnPhoneChanged(phone); ctx.Services.AddSingleton(state);
        var cut = ctx.Render<IPop.Web.Pages.Tickets>(p => p.Add(x => x.Id, Id));
        cut.WaitForAssertion(() => Assert.Contains("Wifi mati", cut.Markup));
        return (ctx, cut, api);
    }

    private static void Send(IRenderedComponent<IPop.Web.Pages.Tickets> cut, string text)
    {
        cut.Find("textarea[aria-label='Reply to ICT']").Input(text);
        cut.Find("button[aria-label='Send reply']").Click();
    }

    private static void Press(IRenderedComponent<IPop.Web.Pages.Tickets> cut, string label)
        => cut.FindAll(".tk2-fail button").Single(b => b.TextContent.Trim() == label).Click();

    private static string Box(IRenderedComponent<IPop.Web.Pages.Tickets> cut)
        => cut.Find("textarea[aria-label='Reply to ICT']").GetAttribute("value") ?? "";

    [Fact]
    public void A_reply_is_posted_once_and_shows_in_the_chat()
    {
        var (ctx, cut, api) = Open(); using var _ = ctx;
        api.Chat.Add(Mine("m1", "Sudah saya restart"));

        Send(cut, "  Sudah saya restart  ");

        cut.WaitForAssertion(() => Assert.Equal("", Box(cut)));
        Assert.Equal(["Sudah saya restart"], api.Posted);
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".tk-msg")));
        Assert.Empty(cut.FindAll(".tk2-fail"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Try_again_sends_only_when_the_chat_does_not_already_have_it(bool delivered)
    {
        var (ctx, cut, api) = Open(a => { a.ReplyStatus = HttpStatusCode.ServiceUnavailable; a.Chat.Add(Mine("old", "halo", T0)); });
        using var _ = ctx;
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".tk-msg")));
        Send(cut, "halo");   // the same words as an older message must not count as delivered
        cut.WaitForAssertion(() => Assert.Contains("Not sent", cut.Find(".tk2-fail").TextContent));
        if (delivered) api.Chat.Add(Mine("new", "halo"));
        api.ReplyStatus = HttpStatusCode.OK;

        Press(cut, "Try again");

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".tk2-fail")));
        Assert.Equal(delivered ? 1 : 2, api.Posted.Count);
        Assert.True(Guid.TryParseExact(api.Keys[0], "D", out var parsed));
        Assert.All(api.Keys, k => Assert.Equal(api.Keys[0], k));   // same words, same key: iDesk keeps one
    }

    [Theory]
    [InlineData("halo", true)]          // taken back and sent as it was: still the same message
    [InlineData("halo lagi", false)]    // edited: a new key, or iDesk would keep the old words
    public void An_edited_reply_gets_a_new_key(string sent, bool sameKey)
    {
        var (ctx, cut, api) = Open(a => a.ReplyStatus = HttpStatusCode.ServiceUnavailable); using var _ = ctx;
        Send(cut, "halo");
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".tk2-fail")));
        Press(cut, "Edit");
        cut.WaitForAssertion(() => Assert.Equal("halo", Box(cut)));
        api.ReplyStatus = HttpStatusCode.OK;

        Send(cut, sent);

        cut.WaitForAssertion(() => Assert.Equal(2, api.Keys.Count));
        Assert.Equal(sameKey, api.Keys[0] == api.Keys[1]);
    }

    [Fact]
    public void A_new_message_gets_its_own_key_even_with_the_same_words()
    {
        var (ctx, cut, api) = Open(); using var _ = ctx;

        Send(cut, "ok");
        cut.WaitForAssertion(() => Assert.Equal("", Box(cut)));
        Send(cut, "ok");

        cut.WaitForAssertion(() => Assert.Equal(2, api.Keys.Count));
        Assert.NotEqual(api.Keys[0], api.Keys[1]);
    }

    /// The chat was not read when the reply went out, so nothing tells an old message from this one (the PC clock
    /// is not trusted): "Try again" sends it with the same key and iDesk answers with the message it already has.
    [Fact]
    public void Try_again_after_an_unread_chat_relies_on_the_key()
    {
        var (ctx, cut, api) = Open(a => { a.Offline = true; a.ReplyStatus = HttpStatusCode.ServiceUnavailable; }); using var _ = ctx;
        Send(cut, "halo");
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".tk2-fail")));
        api.Offline = false; api.ReplyStatus = HttpStatusCode.OK;
        api.Chat.Add(Mine("new", "halo"));

        Press(cut, "Try again");

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".tk-msg")));
        Assert.Empty(cut.FindAll(".tk2-fail"));
        Assert.Equal(2, api.Keys.Count);
        Assert.Equal(api.Keys[0], api.Keys[1]);
    }

    [Fact]
    public void Try_again_waits_when_the_chat_cannot_be_checked()
    {
        var (ctx, cut, api) = Open(a => a.ReplyStatus = HttpStatusCode.ServiceUnavailable); using var _ = ctx;
        Send(cut, "halo");
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".tk2-fail")));
        api.Offline = true; api.ReplyStatus = HttpStatusCode.OK;

        Press(cut, "Try again");

        cut.WaitForAssertion(() => Assert.Contains("check", cut.Find(".tk2-fail").TextContent));
        Assert.Single(api.Posted);
    }

    [Fact]
    public void Edit_puts_the_unsent_text_back_in_the_box()
    {
        var (ctx, cut, api) = Open(a => a.ReplyStatus = HttpStatusCode.ServiceUnavailable); using var _ = ctx;
        Send(cut, "halo");
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".tk2-fail")));

        Press(cut, "Edit");

        cut.WaitForAssertion(() => Assert.Equal("halo", Box(cut)));
        Assert.Empty(cut.FindAll(".tk-msg"));
        Assert.Single(api.Posted);
    }

    [Fact]
    public void A_refused_reply_shows_what_idesk_said()
    {
        var (ctx, cut, _) = Open(a => { a.ReplyStatus = HttpStatusCode.BadRequest; a.ReplyError = "This ticket is closed."; });
        using var __ = ctx;

        Send(cut, "halo");

        cut.WaitForAssertion(() => Assert.Contains("This ticket is closed.", cut.Find(".tk2-fail").TextContent));
    }

    [Theory]
    [InlineData("CLOSED", "This ticket is closed")]
    [InlineData("CANCELLED", "This ticket was cancelled")]
    public void A_finished_ticket_offers_a_new_one_instead_of_the_box(string status, string text)
    {
        foreach (var phone in new[] { false, true })
        {
            var (ctx, cut, _) = Open(a => a.Ticket = Detail(status), phone); using var __ = ctx;
            var done = cut.Find(".tk2-done");
            Assert.Contains(text, done.TextContent);
            Assert.Equal("/tickets/new", done.QuerySelector("a")!.GetAttribute("href"));
            Assert.Empty(cut.FindAll("textarea"));
        }
    }

    [Fact]
    public void Side_panel_shows_the_requested_time_and_hides_rows_without_data()
    {
        var (ctx, cut, _) = Open(a => a.Ticket = Detail("TODO", "2026-10-13", "09:00")); using var __ = ctx;
        var side = cut.Find(".tk2-side").TextContent;
        Assert.Contains("Requested time", side); Assert.Contains("Tue 13 Oct, 09:00", side);
        Assert.DoesNotContain("ICT visit", side);
        Assert.DoesNotContain("Assigned to", side);
        Assert.DoesNotContain("Target", side);
        Assert.Contains("Ticket created", side); Assert.Contains("Created", side);
    }

    [Fact]
    public void Activity_starts_with_the_creation_and_ends_with_the_last_update()
    {
        var synced = TicketUi.Activity(Detail("CANCELLED", updatedAt: T0.AddDays(1)), T0.AddDays(2));
        Assert.Equal(["Last update", "Ticket created"], synced.Select(r => r.Text.Value));

        var known = TicketUi.Activity(Detail("RESOLVED", updatedAt: T0.AddHours(1),
            events: [new("created", null, "TODO", null, T0), new("resolved", "TODO", "RESOLVED", null, T0.AddHours(1))]), T0.AddDays(2));
        Assert.Equal(2, known.Count);

        var sending = TicketUi.Activity(Detail("SENDING", updatedAt: T0.AddHours(1)), T0.AddDays(2));
        Assert.DoesNotContain("Last update", sending.Select(r => r.Text.Value));
    }

    [Fact]
    public void Requested_time_is_the_visit_idesk_has_else_the_picked_slot()
    {
        var visit = new TicketVisitDto(T0.AddDays(10), T0.AddDays(10).AddHours(1));
        Assert.Equal("Tue 13 Oct, 09:00", TicketUi.RequestedTime(Detail(date: "2026-10-13", time: "09:00")));
        var moved = TicketUi.Local(visit.Start).ToString("ddd d MMM, HH:mm", System.Globalization.CultureInfo.GetCultureInfo("en-GB"));
        Assert.Equal(moved, TicketUi.RequestedTime(Detail(date: "2026-10-13", time: "09:00", visit: visit)));
        Assert.Equal(moved, TicketUi.RequestedTime(Detail(visit: visit)));
        Assert.Null(TicketUi.RequestedTime(Detail()));
    }

    [Fact]
    public async Task Phone_back_lets_the_browser_go_back_instead_of_racing_it_with_a_navigation()
    {
        var (ctx, cut, _) = Open(phone: true, js: j =>
        {
            j.Setup<bool>("ipop.mobile.pushDetail", _ => true).SetResult(true);
            j.Setup<bool>("ipop.mobile.backDetail", _ => true).SetResult(true);
        });
        using var __ = ctx;
        var nav = ctx.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo($"/tickets/{Id}");

        cut.Find("button[aria-label='Back to Tickets']").Click();

        Assert.EndsWith($"/tickets/{Id}", nav.Uri);   // the popstate that follows calls MobileBack
        Assert.DoesNotContain(ctx.JSInterop.Invocations, i => i.Identifier == "ipop.mobile.popDetail");
        await cut.InvokeAsync(cut.Instance.MobileBack);
        Assert.EndsWith("/tickets", nav.Uri);
    }

    [Fact]
    public void A_chat_that_shows_a_reply_clears_its_not_sent_bubble_but_an_accepted_one_picks_first()
    {
        var replies = new TicketReplies();
        var lost = replies.Add(Id, "halo", DateTime.UtcNow, []);
        lost.Fail("Not sent.", mayHaveArrived: true);
        var again = replies.Add(Id, "halo", DateTime.UtcNow, []);
        again.Accept();

        replies.Settle(Id, [Mine("m1", "halo")]);
        Assert.Same(lost, Assert.Single(replies.Pending(Id)));

        replies.Settle(Id, [Mine("m1", "halo"), Mine("m2", "halo")]);
        Assert.Empty(replies.Pending(Id));
    }

    [Fact]
    public void Delivery_match_ignores_old_other_side_and_already_claimed_messages()
    {
        var sentAt = DateTime.UtcNow;
        var chat = new[]
        {
            Mine("known", "a < b\nok", sentAt), new TicketMessageDto("ict", "Rudi", false, "a < b\nok", [], sentAt),
            Mine("hit", "a < b\nok", sentAt),
        };
        var replies = new TicketReplies();
        var reply = replies.Add(Id, "a &lt; b  \r\nok", sentAt, ["known"]);
        Assert.Equal("hit", replies.FindDelivered(reply, chat)?.Id);
        replies.Delivered(Id, reply, "hit");
        Assert.Null(replies.FindDelivered(replies.Add(Id, "a < b\nok", sentAt, ["known"]), chat));

    }

    /// The PC clock can be minutes or years off iDesk's, so it decides nothing: without a chat read at send time
    /// a failed reply is never matched, and an accepted one is dropped by the first read (iDesk has it).
    [Fact]
    public void A_reply_sent_before_the_chat_was_read_is_not_matched_by_time()
    {
        var replies = new TicketReplies();
        var lost = replies.Add(Id, "halo", DateTime.UtcNow, null);
        lost.Fail("Not sent.", mayHaveArrived: true);
        replies.Add(Id, "sudah", DateTime.UtcNow, null).Accept();
        var chat = new[] { Mine("o", "halo", DateTime.UtcNow.AddSeconds(5)) };

        Assert.Null(replies.FindDelivered(lost, chat));
        replies.Settle(Id, chat);

        Assert.Same(lost, Assert.Single(replies.Pending(Id)));
    }

    [Fact]
    public void Clearing_the_box_forgets_the_key_of_the_reply_taken_back()
    {
        var replies = new TicketReplies();
        var first = replies.Add(Id, "halo", DateTime.UtcNow, []);
        first.Fail("Not sent.", mayHaveArrived: true);
        replies.TakeBack(Id, first);
        replies.SetDraft(Id, "");

        Assert.NotEqual(first.RequestId, replies.Add(Id, "halo", DateTime.UtcNow, []).RequestId);
    }
}
