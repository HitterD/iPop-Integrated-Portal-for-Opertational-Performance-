using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using IPop.Application.MeetingRooms;
using IPop.Web.Components.Calls;
using IPop.Web.Components.Mail;
using IPop.Web.Components.Meetings;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Meeting rooms 10, PR B: the Invite panel, its iPop Chat picker, the dialog after booking, the in-meeting popover and the
/// mail invitation panel.
[Collection("AvatarPhotos")]
public class MeetingInviteUiTests
{
    private static readonly Guid Meeting = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid Me = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Room1 = Guid.Parse("44444444-4444-4444-8444-444444444441"), Room2 = Guid.Parse("44444444-4444-4444-8444-444444444442");

    private static MeetingInvitationDto Dto(string passcode = "083920") => new(Meeting, "482193706", passcode, "Weekly ops sync", "kalosi", "Kalosi",
        new DateTime(2026, 12, 22, 3, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 22, 4, 0, 0, DateTimeKind.Utc), Me, "Rina Kusuma", 420);

    [Fact]
    public void Copy_buttons_copy_the_text_the_link_and_the_numbers()
    {
        using var ctx = Context(new Api { Invitation = Dto() });
        ctx.JSInterop.Setup<bool>("ipopLinks.copy", _ => true).SetResult(true);
        var cut = Panel(ctx);
        string Last() => (string)ctx.JSInterop.Invocations["ipopLinks.copy"][^1].Arguments[0]!;

        cut.Find(".minv-copy").Click();
        cut.WaitForAssertion(() => Assert.Contains("Invitation copied.", cut.Find(".minv-status").TextContent));
        Assert.Equal(MeetingInvitationText.Full(Dto(), "http://localhost/"), Last());
        cut.Find(".minv-s-link").Click();
        cut.WaitForAssertion(() => Assert.Contains("Link copied.", cut.Find(".minv-status").TextContent));
        Assert.Equal("http://localhost/calls/j/482193706#p=083920", Last());
        cut.FindAll(".minv-ib")[0].Click();
        cut.WaitForAssertion(() => Assert.Equal("482 193 706", Last()));
        cut.FindAll(".minv-ib")[1].Click();
        cut.WaitForAssertion(() => Assert.Equal("083920", Last()));
        Assert.Contains("Requires office network or VPN.", cut.Find(".minv-net").TextContent);
    }

    [Fact]
    public void A_refused_clipboard_shows_the_text_to_copy_by_hand()
    {
        using var ctx = Context(new Api { Invitation = Dto() });
        ctx.JSInterop.Setup<bool>("ipopLinks.copy", _ => true).SetResult(false);
        var cut = Panel(ctx);
        cut.Find(".minv-copy").Click();
        cut.WaitForAssertion(() => Assert.Contains("Passcode: 083 920", cut.Find(".minv-manual").TextContent));
        Assert.Contains("Couldn't copy.", cut.Find(".minv-status").TextContent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhatsApp_copies_the_whole_text_and_says_so_whether_or_not_the_app_opens(bool copied)
    {
        using var ctx = Context(new Api { Invitation = Dto() });
        ctx.JSInterop.Setup<bool>("ipopInvite.whatsApp", _ => true).SetResult(copied);
        var cut = Panel(ctx);
        cut.Find(".minv-s-wa").Click();
        cut.WaitForAssertion(() => cut.Find(".minv-status p"));
        var call = Assert.Single(ctx.JSInterop.Invocations["ipopInvite.whatsApp"]);
        Assert.Equal(MeetingInvitationText.WhatsApp(Dto(), "http://localhost/"), call.Arguments[0]);
        Assert.StartsWith("whatsapp://send?text=", (string)call.Arguments[1]!);
        if (copied) Assert.Equal("Invitation copied. If WhatsApp doesn't open, paste it into your chat.", cut.Find(".minv-status").TextContent.Trim());
        else Assert.Contains("#p=083920", cut.Find(".minv-manual").TextContent);
    }

    [Fact]
    public void A_changed_passcode_is_read_again()
    {
        var api = new Api { Invitation = Dto() };
        using var ctx = Context(api);
        var cut = Panel(ctx, p => p.Add(c => c.Stamp, "083920"));
        api.Invitation = Dto("555111");
        cut.Render(p => p.Add(c => c.MeetingId, Meeting).Add(c => c.Stamp, "555111"));
        cut.WaitForAssertion(() => Assert.Contains("555 111", cut.Markup));
        Assert.DoesNotContain("083920", cut.Markup);
    }

    [Fact]
    public void Not_allowed_and_failed_are_told_apart()
    {
        var api = new Api { Status = HttpStatusCode.NotFound };
        using var ctx = Context(api);
        var cut = ctx.Render<MeetingInvitePanel>(p => p.Add(c => c.MeetingId, Meeting));
        cut.WaitForAssertion(() => Assert.Contains("no longer available", cut.Markup));
        var quiet = ctx.Render<MeetingInvitePanel>(p => p.Add(c => c.MeetingId, Meeting).Add(c => c.Quiet, true));
        quiet.WaitForAssertion(() => Assert.Equal("", quiet.Markup.Trim()));

        api.Status = HttpStatusCode.InternalServerError;
        var failed = ctx.Render<MeetingInvitePanel>(p => p.Add(c => c.MeetingId, Meeting));
        failed.WaitForAssertion(() => Assert.Contains("can't be loaded right now", failed.Markup));
        (api.Status, api.Invitation) = (HttpStatusCode.OK, Dto());
        failed.Find(".minv-retry").Click();
        failed.WaitForAssertion(() => Assert.Contains("482 193 706", failed.Markup));
    }

    // ---------------------------------------------------------------- iPop Chat

    [Fact]
    public void Groups_get_the_text_without_a_link_preview_and_only_the_failed_ones_are_retried()
    {
        var api = new Api { Invitation = Dto(), FailRoom = Room2 };
        using var ctx = Context(api);
        var cut = Panel(ctx);
        cut.Find(".minv-s-chat").Click();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".minv-pick").Count));
        Assert.True(cut.Find(".minv-send").HasAttribute("disabled"));
        cut.FindAll(".minv-pick")[0].Click();
        cut.FindAll(".minv-pick")[1].Click();
        Assert.Contains("Invite 2", cut.Find(".minv-send").TextContent);
        cut.Find(".minv-send").Click();
        cut.WaitForAssertion(() => Assert.Contains("Invitation sent to 1 group. Couldn't send to", cut.Find(".minv-note.bad").TextContent));

        api.FailRoom = null;
        cut.Find(".minv-send").Click();
        cut.WaitForAssertion(() => Assert.Contains("Invitation sent to 1 group.", cut.Find(".minv-status").TextContent));
        Assert.Equal(3, api.Messages.Count);                       // two, then the failed one again
        Assert.Single(api.Messages, m => m.Room == Room1);
        foreach (var (_, body) in api.Messages)
        {
            var e = JsonDocument.Parse(body).RootElement;
            Assert.Equal(MeetingInvitationText.Full(Dto(), "http://localhost/"), e.GetProperty("content").GetString());
            Assert.True(e.GetProperty("linkPreviewOff").GetBoolean());
        }
        Assert.DoesNotContain(api.Paths, p => p.Contains("083920") || p.Contains("link-preview"));
    }

    [Fact]
    public void People_are_invited_by_the_server_and_the_answer_says_what_happened_to_each()
    {
        var api = new Api { Invitation = Dto(), WithPeople = true };
        using var ctx = Context(api);
        var cut = Panel(ctx);
        cut.Find(".minv-s-chat").Click();
        cut.WaitForAssertion(() => Assert.Equal(4, cut.FindAll(".minv-pick").Count));
        cut.FindAll(".minv-pick").Single(b => b.TextContent.Contains("Andi")).Click();
        cut.FindAll(".minv-pick").Single(b => b.TextContent.Contains("Budi")).Click();
        api.InviteAnswer = $$"""{"results":[{"userId":"{{Andi}}","result":"invited","rang":true},{"userId":"{{Budi}}","result":"removed","rang":false}]}""";
        cut.Find(".minv-send").Click();
        cut.WaitForAssertion(() => Assert.Contains("Budi was taken off this meeting.", cut.Find(".minv-note.bad").TextContent));
        Assert.Contains("Invited 1 person. Calling them now.", cut.Find(".minv-note.bad").TextContent);
        Assert.Contains(Andi.ToString(), Assert.Single(api.Invites));
        Assert.Empty(api.Messages);                                   // no link by chat: being invited is enough
        Assert.Contains("Invite 1", cut.Find(".minv-send").TextContent); // only Budi is left
    }

    [Fact]
    public void A_guest_inside_the_meeting_invites_people_without_seeing_a_passcode_or_groups()
    {
        var api = new Api { Status = HttpStatusCode.NotFound, WithPeople = true, InviteAnswer = $$"""{"results":[{"userId":"{{Andi}}","result":"invited","rang":true}]}""" };
        using var ctx = Context(api);
        var cut = ctx.Render<MeetingInvitePanel>(p => p.Add(c => c.MeetingId, Meeting).Add(c => c.InMeeting, true));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".minv-pick").Count));
        Assert.Empty(cut.FindAll(".minv-copy, .minv-back"));
        cut.FindAll(".minv-pick").Single(b => b.TextContent.Contains("Andi")).Click();
        cut.Find(".minv-send").Click();
        cut.WaitForAssertion(() => Assert.Contains("Invited 1 person. Calling them now.", cut.Find("[role=status]").TextContent));
    }

    [Fact]
    public void In_a_locked_room_the_server_refusal_is_shown()
    {
        var api = new Api { Invitation = Dto(), WithPeople = true, InviteStatus = HttpStatusCode.Conflict, InviteAnswer = """{"code":"room_locked","message":"The room is locked. Only the organizer can invite people."}""" };
        using var ctx = Context(api);
        var cut = Panel(ctx);
        cut.Find(".minv-s-chat").Click();
        cut.WaitForAssertion(() => Assert.Equal(4, cut.FindAll(".minv-pick").Count));
        cut.FindAll(".minv-pick").Single(b => b.TextContent.Contains("Andi")).Click();
        cut.Find(".minv-send").Click();
        cut.WaitForAssertion(() => Assert.Contains("Only the organizer can invite people.", cut.Find(".minv-note.bad").TextContent));
    }

    // ---------------------------------------------------------------- BIGIS 1070: ready for the next name

    [Fact]
    public void Picking_a_searched_person_clears_the_search_and_keeps_the_cursor()
    {
        // The search finds Andi as a person only; the unfiltered list also holds the direct chat with Andi.
        var api = new Api { Invitation = Dto(), WithPeople = true, PeopleOnly = true };
        using var ctx = Context(api);
        var cut = Panel(ctx);
        cut.Find(".minv-s-chat").Click();
        cut.WaitForAssertion(() => Assert.Equal(4, cut.FindAll(".minv-pick").Count));
        cut.Find(".minv-search input").Input("finance");
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".minv-pick")));
        var focused = Focuses(ctx);

        cut.Find(".minv-pick").Click();

        cut.WaitForAssertion(() => Assert.Equal(4, cut.FindAll(".minv-pick").Count));   // the whole list again, Andi once
        Assert.Equal("", cut.Find(".minv-search input").GetAttribute("value"));
        Assert.Equal("true", cut.FindAll(".minv-pick").Single(b => b.TextContent.Contains("Andi")).GetAttribute("aria-checked"));
        Assert.Contains("Invite 1", cut.Find(".minv-send").TextContent);
        Assert.Equal(focused + 1, Focuses(ctx));
    }

    [Fact]
    public void Unchecking_keeps_what_was_typed()
    {
        var api = new Api { Invitation = Dto(), WithPeople = true, PeopleOnly = true };
        using var ctx = Context(api);
        var cut = Panel(ctx);
        cut.Find(".minv-s-chat").Click();
        cut.WaitForAssertion(() => Assert.Equal(4, cut.FindAll(".minv-pick").Count));
        cut.FindAll(".minv-pick").Single(b => b.TextContent.Contains("Andi")).Click();
        cut.Find(".minv-search input").Input("finance");
        cut.WaitForAssertion(() => Assert.Contains(api.Paths, p => p.StartsWith("/api/chat/people")));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".minv-pick")));
        var focused = Focuses(ctx);

        cut.Find(".minv-pick").Click();

        Assert.Equal("finance", cut.Find(".minv-search input").GetAttribute("value"));
        Assert.Contains("disabled", cut.Find(".minv-send").OuterHtml);
        Assert.Equal(focused, Focuses(ctx));
    }

    [Fact]
    public void On_a_phone_ticking_a_listed_chat_does_not_open_the_keyboard()
    {
        using var ctx = Context(new Api { Invitation = Dto(), WithPeople = true });
        ctx.Services.GetRequiredService<PhoneState>().OnPhoneChanged(true);
        var cut = Panel(ctx);
        cut.Find(".minv-s-chat").Click();
        cut.WaitForAssertion(() => Assert.Equal(4, cut.FindAll(".minv-pick").Count));
        cut.FindAll(".minv-pick")[0].Click();
        Assert.Equal(0, Focuses(ctx));
    }

    private static int Focuses(BunitContext ctx) => ctx.JSInterop.Invocations["Blazor._internal.domWrapper.focus"].Count;

    // ---------------------------------------------------------------- after booking

    [Fact]
    public async Task Booked_answer_without_a_meeting_id_gives_no_dialog_and_no_error()
    {
        static HttpResponseMessage Res(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        var ok = await MeetingBookedDialog.ReadAsync(Res($$"""{"meetingId":"{{Meeting}}"}"""), "kalosi", "Kalosi", "Sync", "Today");
        Assert.Equal(Meeting, ok!.MeetingId);
        foreach (var bad in new[] { "", "nope", "null", "[]", "{}", """{"meetingId":null}""", """{"meetingId":"x"}""" })
            Assert.Null(await MeetingBookedDialog.ReadAsync(Res(bad), "kalosi", "Kalosi", "Sync", "Today"));
    }

    [Fact]
    public void Booked_dialog_shows_the_panel_and_closes()
    {
        using var ctx = Context(new Api { Invitation = Dto() });
        var closed = 0;
        var cut = ctx.Render<MeetingBookedDialog>(p => p.Add(c => c.Booked, new MeetingBookedDialog.Info(Meeting, "kalosi", "Kalosi", "Weekly ops sync", "Tue 22 Dec · 10:00–11:00"))
            .Add(c => c.OnClose, () => closed++));
        cut.WaitForAssertion(() => Assert.Contains("482 193 706", cut.Markup));
        Assert.Equal("Kalosi is booked", cut.Find("#minv-booked-t").TextContent);
        cut.Find(".minv-done").Click();
        cut.Find(".minv-booked").KeyDown("Escape");
        Assert.Equal(2, closed);
    }

    // ---------------------------------------------------------------- booking detail

    [Theory]
    [InlineData("room", "accept", true)]
    [InlineData("room", "decline", false)]
    [InlineData("voice", "accept", false)]
    public void Only_room_bookings_get_Invite_others_keep_Copy_link(string kind, string rsvp, bool invite)
    {
        using var ctx = Context(new Api { Invitation = Dto() });
        var now = DateTime.UtcNow;
        var cut = ctx.Render<MeetingDetail>(p => p.Add(c => c.Model, new MeetingDetailModel
        {
            MeetingId = Meeting, Title = "Sync", StartAt = now.AddHours(1), EndAt = now.AddHours(2), Kind = kind, RoomKey = kind == "room" ? "kalosi" : null,
            JoinRoomName = "meeting-x", OrganizerName = "Rina", MyResponse = rsvp,
        }));
        Assert.Equal(invite, cut.FindAll(".acts .act.invite").Count == 1);
        Assert.Equal(!invite, cut.FindAll(".acts .act.copy").Count == 1);
    }

    // ---------------------------------------------------------------- in the meeting

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void In_the_meeting_everyone_gets_Invite_and_only_invitees_see_the_passcode(bool invited)
    {
        var api = new Api { Invitation = Dto() };
        if (invited) api.MeetingJson = $$"""{"id":"{{Meeting}}","organizerId":"{{Guid.NewGuid()}}","roomPassword":"083920","meetingCode":"482193706"}""";
        using var ctx = Context(api);
        var state = ctx.Services.GetRequiredService<MeetingRoomState>();
        state.SetForTest(new("kalosi", "Kalosi", "hall-kalosi", "wss://x", "t", true, Me.ToString()));
        state.OnRoomMetadata($$$"""{"booking":{"meetingId":"{{{Meeting}}}","organizerId":"{{{Guid.NewGuid()}}}","endAt":"{{{DateTime.UtcNow.AddHours(1):o}}}"}}""");
        var cut = ctx.Render<MeetingRoomOverlay>();
        if (!invited)
        {
            cut.WaitForAssertion(() => Assert.Contains(api.Paths, p => p == $"/api/meetings/{Meeting}"));
            Assert.Single(cut.FindAll("button.mr-invite:not([disabled])"));
            Assert.Empty(cut.FindAll(".mr-copy"));
            Assert.DoesNotContain("083", WithoutIds(cut.Markup));
            return;
        }
        cut.WaitForAssertion(() => cut.Find("button.mr-invite"));
        cut.Find("button.mr-invite").Click();
        cut.WaitForAssertion(() => Assert.Contains("083 920", cut.Find(".mr-invpop").TextContent));
        // People and Invite share the corner: one at a time.
        cut.Find("button.mr-people-btn").Click();
        Assert.Empty(cut.FindAll(".mr-invpop"));
        Assert.Single(cut.FindAll(".mr-people"));
    }

    private static MeetingRoomState Inside(BunitContext ctx, bool locked = false)
    {
        var state = ctx.Services.GetRequiredService<MeetingRoomState>();
        state.SetForTest(new("kalosi", "Kalosi", "hall-kalosi", "wss://x", "t", true, Me.ToString()));
        var lockJson = locked ? $",\"locked\":{{\"at\":\"{DateTime.UtcNow:o}\",\"by\":\"Rina\"}}" : "";
        state.OnRoomMetadata($$$"""{"booking":{"meetingId":"{{{Meeting}}}","organizerId":"{{{Guid.NewGuid()}}}","endAt":"{{{DateTime.UtcNow.AddHours(1):o}}}"{{{lockJson}}}}}""");
        return state;
    }

    private static string MeetingWith(string passcode) =>
        $$"""{"id":"{{Meeting}}","organizerId":"{{Guid.NewGuid()}}","roomPassword":"{{passcode}}","meetingCode":"482193706"}""";

    /// Smoke of #171: the host changed the passcode and an invitee inside kept sharing the dead link.
    [Fact]
    public async Task Inside_the_meeting_a_changed_passcode_is_read_again_and_a_removed_person_loses_it()
    {
        var api = new Api { Invitation = Dto(), MeetingJson = MeetingWith("083920") };
        using var ctx = Context(api);
        var state = Inside(ctx);
        async Task Until(Func<bool> ok) { for (var i = 0; i < 200 && !ok(); i++) await Task.Delay(10); Assert.True(ok()); }
        await Until(() => state.RoomPassword == "083920");

        (api.MeetingJson, api.Invitation) = (MeetingWith("555111"), Dto("555111"));
        var asked = api.Paths.Count;
        state.OnMeetingChanged(Guid.NewGuid());                 // someone else's meeting
        Assert.Equal(asked, api.Paths.Count);
        state.OnMeetingChanged(Meeting);
        await Until(() => state.RoomPassword == "555111");

        api.MeetingStatus = HttpStatusCode.InternalServerError; // a hiccup keeps what is known
        asked = api.Paths.Count;
        state.OnMeetingChanged(Meeting);
        await Until(() => api.Paths.Count > asked);
        await Task.Delay(50);
        Assert.Equal("555111", state.RoomPassword);

        api.MeetingStatus = HttpStatusCode.NotFound;            // removed from the invite, or declined
        state.OnMeetingChanged(Meeting);
        await Until(() => state.RoomPassword is null && state.MeetingCode is null);
        var cut = ctx.Render<MeetingRoomOverlay>();
        Assert.DoesNotContain("555", WithoutIds(cut.Markup));
    }

    /// Markup without Guids and bUnit's event numbers: three digits also turn up in those by chance.
    internal static string WithoutIds(string markup) => System.Text.RegularExpressions.Regex.Replace(markup,
        "blazor:[\\w:.-]+=\"[^\"]*\"|[0-9a-fA-F]{8}-?(?:[0-9a-fA-F]{4}-?){3}[0-9a-fA-F]{12}", "");

    [Fact]
    public void Digits_in_an_id_are_not_a_shown_passcode()
    {
        Assert.Equal("<b  id=\"x-\">555 111</b>", WithoutIds("<b blazor:onclick=\"555\" id=\"x-55500000-0000-4555-8000-000000000555\">555 111</b>"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Phone_header_says_Locked_for_as_long_as_the_room_is_locked(bool locked)
    {
        using var ctx = Context(new Api { MeetingJson = MeetingWith("083920") });
        ctx.Services.GetRequiredService<PhoneState>().OnPhoneChanged(true);
        Inside(ctx, locked);
        var cut = ctx.Render<MeetingRoomOverlay>();
        Assert.Equal(locked ? "Locked" : null, cut.FindAll(".m-meet-top .m-meet-locked").SingleOrDefault()?.TextContent.Trim());
    }

    // ---------------------------------------------------------------- mail invitation

    [Theory]
    [InlineData("SJA Hall · Kalosi", HttpStatusCode.OK, true)]
    [InlineData("SJA Hall · Kalosi", HttpStatusCode.NotFound, false)]
    [InlineData("SJA Hall · Kalosi", HttpStatusCode.InternalServerError, false)]
    [InlineData("Lobby", HttpStatusCode.OK, false)]
    public void Mail_panel_adds_the_invitation_for_rooms_and_answering_always_works(string location, HttpStatusCode status, bool shown)
    {
        var api = new Api { Invitation = Dto(), Status = status };
        using var ctx = Context(api);
        var answers = new List<string>();
        var cut = ctx.Render<MeetingRsvpPanel>(p => p
            .Add(c => c.Meeting, new MeetingRsvpPanel.MeetingModel(Meeting, "Sync", DateTime.UtcNow.AddHours(1), DateTime.UtcNow.AddHours(2), location, null))
            .Add(c => c.OnRespond, EventCallback.Factory.Create<(string Response, string? Note)>(this, r => answers.Add(r.Response))));
        var asked = $"/api/meeting-rooms/meetings/{Meeting}/invitation";
        if (location == "Lobby") Assert.DoesNotContain(asked, api.Paths);
        else cut.WaitForAssertion(() => Assert.Contains(asked, api.Paths));
        cut.WaitForAssertion(() => Assert.Equal(shown, cut.FindAll(".minv-copy").Count == 1));
        if (status == HttpStatusCode.InternalServerError) cut.WaitForAssertion(() => Assert.Contains("can't be loaded right now", cut.Markup));
        cut.Find(".rsvp-btn.accept").Click();
        cut.WaitForAssertion(() => Assert.Equal(["accept"], answers));
    }

    // ---------------------------------------------------------------- harness

    private static IRenderedComponent<MeetingInvitePanel> Panel(BunitContext ctx, Action<ComponentParameterCollectionBuilder<MeetingInvitePanel>>? more = null)
    {
        var cut = ctx.Render<MeetingInvitePanel>(p => { p.Add(c => c.MeetingId, Meeting); more?.Invoke(p); });
        cut.WaitForAssertion(() => cut.Find(".minv-copy"));
        return cut;
    }

    private static BunitContext Context(Api api)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api, disposeHandler: false) { BaseAddress = new Uri("http://localhost/") };
        var js = ctx.JSInterop.JSRuntime;
        var auth = new AuthState(http, js);
        typeof(AuthState).GetProperty(nameof(AuthState.Me))!.SetValue(auth,
            new DirectoryEmployeeDto("ME", "Me", null, null, null, null, null, null, "me@x", null, null, "on", UserId: Me));
        var calls = new CallState(auth, http, js);
        var toasts = new ToastService();
        ctx.Services.AddSingleton(new PhoneState(js));
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(calls);
        ctx.Services.AddSingleton(new MeetingRoomState(auth, js, calls, toasts));
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(new ConfirmService());
        ctx.Services.AddSingleton<PeopleLinks>();
        ctx.Services.AddSingleton<CalendarLinks>();
        ctx.Services.AddScoped<MailComposerHost>();
        ctx.Services.AddScoped<HubApi>();
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddScoped<OverlayStack>();
        return ctx;
    }

    private static readonly Guid Andi = Guid.Parse("a0000000-0000-4000-8000-0000000000a1"), Budi = Guid.Parse("a0000000-0000-4000-8000-0000000000b1");

    private sealed class Api : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
        public MeetingInvitationDto? Invitation { get; set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string? MeetingJson { get; set; }
        public HttpStatusCode MeetingStatus { get; set; } = HttpStatusCode.OK;
        public Guid? FailRoom { get; set; }
        /// Two direct chats (Andi, Budi) next to the two groups.
        public bool WithPeople { get; set; }
        /// Searching finds no chat, only Andi as a person.
        public bool PeopleOnly { get; set; }
        public string? InviteAnswer { get; set; }
        public HttpStatusCode InviteStatus { get; set; } = HttpStatusCode.OK;
        public List<string> Invites { get; } = [];
        private readonly List<string> paths = [];
        private readonly List<(Guid Room, string Body)> messages = [];
        public List<string> Paths { get { lock (paths) return [.. paths]; } }
        public List<(Guid Room, string Body)> Messages { get { lock (messages) return [.. messages]; } }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            lock (paths) paths.Add(uri.PathAndQuery);
            var path = uri.AbsolutePath;
            if (path.EndsWith("/invitation")) return Status == HttpStatusCode.OK ? Raw(Status, JsonSerializer.Serialize(Invitation, Web)) : Raw(Status, "{}");
            if (path == $"/api/meetings/{Meeting}" && MeetingJson is { } m) return Raw(MeetingStatus, m);
            if (PeopleOnly && path == "/api/chat/rooms/search") return Raw(HttpStatusCode.OK, "{\"items\":[],\"total\":0,\"page\":1,\"pageSize\":15}");
            if (PeopleOnly && path == "/api/chat/people") return Raw(HttpStatusCode.OK, $$"""{"items":[{"id":"{{Andi}}","name":"Andi","department":"Finance"}],"total":1,"page":1,"pageSize":8}""");
            if (path == "/api/chat/rooms" && uri.Query.Contains("groups"))
                return Raw(HttpStatusCode.OK, $$"""{"items":[{"id":"{{Room1}}","type":"group","name":"Ops","lastMessageAt":"2026-12-22T02:00:00Z"},{"id":"{{Room2}}","type":"group","name":"ICT","lastMessageAt":"2026-12-22T01:00:00Z"}],"total":2,"page":1,"pageSize":15}""");
            if (path == $"/api/meeting-rooms/meetings/{Meeting}/invite" && InviteAnswer is { } answer)
            {
                Invites.Add(await request.Content!.ReadAsStringAsync(ct));
                return Raw(InviteStatus, answer);
            }
            if (path == "/api/chat/rooms" && WithPeople) return Raw(HttpStatusCode.OK, $$"""{"items":[{"id":"{{Guid.NewGuid()}}","type":"dm","recipientName":"Andi","recipientUserId":"{{Andi}}","lastMessageAt":"2026-12-22T02:00:00Z"},{"id":"{{Guid.NewGuid()}}","type":"dm","recipientName":"Budi","recipientUserId":"{{Budi}}","lastMessageAt":"2026-12-22T01:00:00Z"}],"total":2,"page":1,"pageSize":15}""");
            if (path == "/api/chat/rooms") return Raw(HttpStatusCode.OK, """{"items":[],"total":0,"page":1,"pageSize":15}""");
            if (request.Method == HttpMethod.Post && path.EndsWith("/messages"))
            {
                var room = Guid.Parse(path.Split('/')[^2]);
                var body = await request.Content!.ReadAsStringAsync(ct);
                lock (messages) messages.Add((room, body));
                return Raw(room == FailRoom ? HttpStatusCode.InternalServerError : HttpStatusCode.OK, "{}");
            }
            return Raw(HttpStatusCode.NotFound, "{}");
        }

        private static HttpResponseMessage Raw(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
