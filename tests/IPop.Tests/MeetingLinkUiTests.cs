using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using Bunit.TestDoubles;
using IPop.Application.MeetingRooms;
using IPop.Web.Components.Calls;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Meeting rooms 10, PR A2 (client): Join a meeting, the prep screen and its states, the organizer's Host controls and
/// the Locked badge. The passcode only ever goes in POST bodies; the page takes it from sessionStorage (meeting-link.js).
public class MeetingLinkUiTests
{
    private static readonly Guid Me = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Org = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid MeetingId = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private const string Code = "482193706", Pc = "483920";

    private sealed class Api : HttpMessageHandler
    {
        public Queue<(HttpStatusCode, string)> Opens { get; } = new();
        public Queue<(HttpStatusCode, string)> Joins { get; } = new();
        public List<(string Method, string Path, string Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.PathAndQuery;
            var body = r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct);
            lock (Calls) Calls.Add((r.Method.Method, path, body));
            if (path == "/api/meeting-rooms/links/open") return Next(Opens);
            if (path == "/api/meeting-rooms/links/join") return Next(Joins);
            if (path == $"/api/meeting-rooms/meetings/{MeetingId}/open") return Next(Opens);
            if (path == $"/api/meeting-rooms/meetings/{MeetingId}/join") return Next(Joins);
            if (path.EndsWith("/lock")) return Raw(HttpStatusCode.OK, """{"locked":true}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Next(Queue<(HttpStatusCode, string)> q) =>
            q.TryDequeue(out var a) ? Raw(a.Item1, a.Item2) : Raw(HttpStatusCode.ServiceUnavailable, "{}");
        public static HttpResponseMessage Raw(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static string Link(string state, DateTime? start = null, string? lockedBy = null) =>
        JsonSerializer.Serialize(new MeetingLinkDto(MeetingId, Code, "kalosi", "Kalosi", "Weekly ops sync", start ?? DateTime.UtcNow.AddMinutes(-5),
            (start ?? DateTime.UtcNow).AddHours(1), Org, "Rina Kusuma", state, (start ?? DateTime.UtcNow.AddMinutes(-5)).AddMinutes(-10),
            [new MeetingRoomPerson(Org, "Rina Kusuma", false, false)], 8, 20, false, lockedBy is null ? null : DateTime.UtcNow, lockedBy),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static BunitContext Ctx(Api api, string? storedPasscode = Pc)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.Setup<string?>("ipopMeetingLink.take", Code).SetResult(storedPasscode);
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
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddScoped<OverlayStack>();
        return ctx;
    }

    private static IRenderedComponent<MeetingLink> Page(BunitContext ctx) => ctx.Render<MeetingLink>(p => p.Add(c => c.Code, Code));

    [Fact]
    public void Ready_shows_the_prep_screen_with_people_and_Join_and_sends_the_passcode_only_in_a_body()
    {
        var api = new Api();
        api.Opens.Enqueue((HttpStatusCode.OK, Link(MeetingLinkState.Ready)));
        using var ctx = Ctx(api);
        var cut = Page(ctx);
        cut.WaitForAssertion(() => Assert.Contains("Join meeting", cut.Markup));
        Assert.Contains("Weekly ops sync", cut.Find(".ml-head").TextContent);
        Assert.Contains("Kalosi · Meeting room", cut.Markup);
        Assert.Contains("8 invited · up to 20 people", cut.Markup);
        Assert.NotNull(cut.Find("video.ml-video"));
        var open = Assert.Single(api.Calls, c => c.Path == "/api/meeting-rooms/links/open");
        Assert.Equal("POST", open.Method);
        Assert.Contains(Pc, open.Body);
        Assert.All(api.Calls, c => Assert.DoesNotContain(Pc, c.Path));
    }

    [Fact]
    public void An_invited_person_gets_the_same_page_by_the_meeting_itself_with_no_passcode_asked_or_sent()
    {
        var api = new Api();
        api.Opens.Enqueue((HttpStatusCode.OK, Link(MeetingLinkState.Ready)));
        api.Joins.Enqueue((HttpStatusCode.ServiceUnavailable, """{"code":"media_unavailable"}"""));
        using var ctx = Ctx(api, storedPasscode: null);
        var cut = ctx.Render<MeetingLink>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.Contains("Join meeting", cut.Markup));
        cut.Find(".ml-btn.primary.big").Click();
        cut.WaitForAssertion(() => Assert.Contains("not reachable right now", cut.Find(".ml-err").TextContent));
        Assert.Equal([$"/api/meeting-rooms/meetings/{MeetingId}/open", $"/api/meeting-rooms/meetings/{MeetingId}/join"],
            api.Calls.Where(c => c.Path.Contains(MeetingId.ToString())).Select(c => c.Path));
        Assert.DoesNotContain(api.Calls, c => c.Path.Contains("/links/"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "password_required", "You're not invited to this meeting")]
    [InlineData(HttpStatusCode.Forbidden, "not_invited", "You're no longer invited")]
    [InlineData(HttpStatusCode.NotFound, "x", "This meeting is not available")]
    [InlineData(HttpStatusCode.BadGateway, "x", "iPop couldn't open the meeting")]
    public void Someone_who_may_not_enter_by_the_meeting_is_told_why(HttpStatusCode status, string code, string title)
    {
        var api = new Api();
        api.Opens.Enqueue((status, $$"""{"code":"{{code}}"}"""));
        using var ctx = Ctx(api, storedPasscode: null);
        var cut = ctx.Render<MeetingLink>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.Equal(title, cut.Find("h1").TextContent));
        Assert.Empty(cut.FindAll(".ml-btn.big"));
    }

    [Fact]
    public void Staying_in_the_other_meeting_keeps_the_preview_running()
    {
        var api = new Api();
        api.Opens.Enqueue((HttpStatusCode.OK, Link(MeetingLinkState.Ready)));
        using var ctx = Ctx(api, storedPasscode: null);
        var rooms = ctx.Services.GetRequiredService<MeetingRoomState>();
        rooms.ConfirmLeave = _ => Task.FromResult(false);
        rooms.SetForTest(new("toraja", "Toraja", "hall-toraja", "ws://localhost:1", "t", true, "me"));
        var cut = ctx.Render<MeetingLink>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => cut.Find(".ml-btn.primary.big"));
        cut.Find(".ml-btn.primary.big").Click();
        cut.WaitForAssertion(() => Assert.False(cut.Find(".ml-btn.primary.big").HasAttribute("disabled")));
        Assert.Empty(ctx.JSInterop.Invocations["ipopMeetingPrep.stop"]);
        Assert.Empty(ctx.JSInterop.Invocations["ipopAudio.stopMicTest"]);
        Assert.Empty(cut.FindAll(".ml-err"));
        Assert.DoesNotContain(api.Calls, c => c.Path.EndsWith("/join"));
    }

    [Fact]
    public void A_first_load_that_fails_offers_Try_again_and_it_works()
    {
        var api = new Api();
        api.Opens.Enqueue((HttpStatusCode.BadGateway, "{}"));
        api.Opens.Enqueue((HttpStatusCode.OK, Link(MeetingLinkState.Ready)));
        using var ctx = Ctx(api, storedPasscode: null);
        var cut = ctx.Render<MeetingLink>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.Equal("Try again", cut.Find(".ml-btn.primary").TextContent.Trim()));
        cut.Find(".ml-btn.primary").Click();
        cut.WaitForAssertion(() => Assert.Contains("Join meeting", cut.Markup));
    }

    [Fact]
    public void Too_early_counts_down_to_the_opening_minute_and_offers_Add_to_Calendar()
    {
        var api = new Api();
        api.Opens.Enqueue((HttpStatusCode.OK, Link(MeetingLinkState.Early, DateTime.UtcNow.AddMinutes(38).AddSeconds(30))));
        using var ctx = Ctx(api);
        var cut = Page(ctx);
        cut.WaitForAssertion(() => Assert.Contains("This meeting hasn't started", cut.Markup));
        Assert.Contains("10 minutes before the start", cut.Markup);
        Assert.Equal("28", cut.FindAll(".ml-count b")[0].TextContent);
        Assert.Equal("min", cut.FindAll(".ml-count small")[0].TextContent);
        cut.Find(".ml-body .ml-btn.primary").Click();
        var ics = Assert.Single(ctx.JSInterop.Invocations["ipopMeetingPrep.downloadIcs"]);
        var text = (string)ics.Arguments[1]!;
        Assert.Contains("URL:http://localhost/calls/j/482193706", text);
        Assert.DoesNotContain(Pc, text);   // calendars outside iPop get the link only
    }

    [Theory]
    [InlineData(MeetingLinkState.Ended, "This meeting has ended", "Go to Meeting Rooms")]
    [InlineData(MeetingLinkState.Cancelled, "This meeting was cancelled", "Rina Kusuma")]
    [InlineData(MeetingLinkState.OldPasscode, "This link no longer works", "Enter new passcode")]
    [InlineData(MeetingLinkState.Locked, "The room is locked", "Message Rina")]
    public void Every_state_has_its_own_page(string state, string title, string text)
    {
        var api = new Api();
        api.Opens.Enqueue((HttpStatusCode.OK, Link(state, lockedBy: state == MeetingLinkState.Locked ? "Rina Kusuma" : null)));
        using var ctx = Ctx(api);
        var cut = Page(ctx);
        cut.WaitForAssertion(() => Assert.Contains(title, cut.Markup));
        Assert.Contains(text, cut.Markup);
        Assert.Empty(cut.FindAll("video"));
    }

    [Fact]
    public void An_old_link_shows_no_booking_header()
    {
        var api = new Api();
        var old = new MeetingLinkDto(Guid.Empty, Code, "", "", "", default, default, Org, "Rina Kusuma", MeetingLinkState.OldPasscode, default, [], 0, 0, false);
        api.Opens.Enqueue((HttpStatusCode.OK, JsonSerializer.Serialize(old, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
        using var ctx = Ctx(api);
        var cut = Page(ctx);
        cut.WaitForAssertion(() => Assert.Contains("This link no longer works", cut.Markup));
        Assert.Empty(cut.FindAll(".ml-head"));
        Assert.Contains("Message Rina", cut.Markup);
    }

    [Fact]
    public void Calendar_file_text_has_no_stray_carriage_return()
    {
        var l = new MeetingLinkDto(MeetingId, Code, "kalosi", "Kalosi", "Ops\rsync, weekly", DateTime.UtcNow, DateTime.UtcNow.AddHours(1), Org, "Rina",
            MeetingLinkState.Early, DateTime.UtcNow, [], 0, 20, false);
        var ics = MeetingLinkIcs.Build(l, "http://localhost/");
        Assert.Contains("SUMMARY:Opssync\\, weekly\r\n", ics);
        Assert.DoesNotContain(Pc, ics);
    }

    [Fact]
    public void A_wrong_link_says_so_and_forgets_the_passcode()
    {
        var api = new Api();
        api.Opens.Enqueue((HttpStatusCode.Forbidden, """{"code":"wrong","triesLeft":4}"""));
        using var ctx = Ctx(api);
        var cut = Page(ctx);
        cut.WaitForAssertion(() => Assert.Contains("This link isn't right", cut.Markup));
        Assert.Single(ctx.JSInterop.Invocations["ipopMeetingLink.forget"]);
    }

    [Fact]
    public void Someone_taken_off_the_meeting_is_told_so_not_that_the_passcode_is_wrong()
    {
        var api = new Api();
        api.Opens.Enqueue((HttpStatusCode.Forbidden, """{"code":"not_invited"}"""));
        using var ctx = Ctx(api);
        var cut = Page(ctx);
        cut.WaitForAssertion(() => Assert.Contains("You're no longer invited", cut.Markup));
        Assert.Contains("Ask the organizer to invite you again.", cut.Markup);
        Assert.Single(ctx.JSInterop.Invocations["ipopMeetingLink.forget"]);
    }

    [Fact]
    public void Join_a_meeting_tells_someone_taken_off_the_meeting()
    {
        var api = new Api();
        api.Opens.Enqueue((HttpStatusCode.Forbidden, """{"code":"not_invited"}"""));
        using var ctx = Ctx(api);
        var cut = ctx.Render<JoinMeetingDialog>(p => p.Add(c => c.Open, true).Add(c => c.Code, Code));
        cut.Find("#jm-pc").Input(Pc);
        cut.Find(".jm-btn.primary").Click();
        cut.WaitForAssertion(() => Assert.Contains("You're no longer invited to this meeting. Ask the organizer to invite you again.", cut.Find("#jm-msg").TextContent));
        Assert.Empty(cut.FindAll(".jm-box.bad"));
    }

    [Fact]
    public void Without_a_stored_passcode_the_page_asks_for_it_with_the_Meeting_ID_filled_in()
    {
        using var ctx = Ctx(new Api(), storedPasscode: null);
        var cut = Page(ctx);
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".jm")));
        Assert.Equal("482 193 706", cut.Find("#jm-id").GetAttribute("value"));
    }

    [Fact]
    public void Join_failing_on_a_lock_shows_the_locked_page()
    {
        var api = new Api();
        api.Opens.Enqueue((HttpStatusCode.OK, Link(MeetingLinkState.Ready)));
        api.Joins.Enqueue((HttpStatusCode.Conflict, """{"code":"locked"}"""));
        api.Opens.Enqueue((HttpStatusCode.OK, Link(MeetingLinkState.Locked, lockedBy: "Rina Kusuma")));
        using var ctx = Ctx(api);
        var cut = Page(ctx);
        cut.WaitForAssertion(() => Assert.Contains("Join meeting", cut.Markup));
        cut.Find(".ml-btn.primary.big").Click();
        cut.WaitForAssertion(() => Assert.Contains("The room is locked", cut.Markup));
        Assert.Contains(api.Calls, c => c.Path == "/api/meeting-rooms/links/join" && c.Body.Contains(Pc));
    }

    // ---------------------------------------------------------------- Join a meeting

    private static IRenderedComponent<JoinMeetingDialog> Dialog(BunitContext ctx) => ctx.Render<JoinMeetingDialog>(p => p.Add(c => c.Open, true));

    [Fact]
    public void Join_a_meeting_wrong_ID_or_passcode_gets_one_message_with_tries_left()
    {
        var api = new Api();
        api.Opens.Enqueue((HttpStatusCode.Forbidden, """{"code":"wrong","triesLeft":4}"""));
        using var ctx = Ctx(api);
        var cut = Dialog(ctx);
        Assert.True(cut.Find(".jm-btn.primary").HasAttribute("disabled"));
        cut.Find("#jm-id").Input("482 193 706");
        cut.Find("#jm-pc").Input("483910");
        Assert.False(cut.Find(".jm-btn.primary").HasAttribute("disabled"));
        cut.Find(".jm-btn.primary").Click();
        cut.WaitForAssertion(() => Assert.Contains("The Meeting ID or passcode isn't right. 4 tries left.", cut.Find("#jm-msg").TextContent));
        Assert.Equal("true", cut.Find("#jm-id").GetAttribute("aria-invalid"));
        Assert.Contains(api.Calls, c => c.Body.Contains("\"code\":\"482193706\"") && c.Body.Contains("483910"));
    }

    [Fact]
    public void Join_a_meeting_too_many_tries_counts_down_and_keeps_Continue_off()
    {
        var api = new Api();
        api.Opens.Enqueue((HttpStatusCode.TooManyRequests, """{"code":"too_many_attempts","retryAfter":272}"""));
        using var ctx = Ctx(api);
        var cut = Dialog(ctx);
        cut.Find("#jm-id").Input(Code);
        cut.Find("#jm-pc").Input("483910");
        cut.Find(".jm-btn.primary").Click();
        cut.WaitForAssertion(() => Assert.Contains("Too many tries. You can try again in", cut.Find("#jm-msg").TextContent));
        Assert.StartsWith("Try again in 4:3", cut.Find(".jm-btn.primary").TextContent.Trim());
        Assert.True(cut.Find(".jm-btn.primary").HasAttribute("disabled"));
    }

    [Fact]
    public void Join_a_meeting_right_keeps_the_passcode_in_the_tab_and_opens_the_prep_screen()
    {
        var api = new Api();
        api.Opens.Enqueue((HttpStatusCode.OK, Link(MeetingLinkState.Ready)));
        using var ctx = Ctx(api);
        var cut = Dialog(ctx);
        cut.Find("#jm-id").Input(Code);
        cut.Find("#jm-pc").Input(Pc);
        cut.Find(".jm-btn.primary").Click();
        var nav = ctx.Services.GetRequiredService<BunitNavigationManager>();
        cut.WaitForAssertion(() => Assert.EndsWith("/calls/j/482193706", nav.Uri));
        var keep = Assert.Single(ctx.JSInterop.Invocations["ipopMeetingLink.keep"]);
        Assert.Equal(new object?[] { Code, Pc }, keep.Arguments.ToArray());
        Assert.DoesNotContain(Pc, nav.Uri);
    }

    // ---------------------------------------------------------------- host controls + locked badge

    [Fact]
    public void Organizer_locks_the_room_from_the_People_panel_and_everyone_sees_Locked()
    {
        var api = new Api();
        using var ctx = Ctx(api);
        var state = ctx.Services.GetRequiredService<MeetingRoomState>();
        state.SetForTest(new("kalosi", "Kalosi", "hall-kalosi", "wss://x", "t", true, Org.ToString()));
        state.OnRoomMetadata($$$"""{"booking":{"meetingId":"{{{MeetingId}}}","organizerId":"{{{Org}}}","endAt":"{{{DateTime.UtcNow.AddHours(1):o}}}"}}""");
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("button.mr-people-btn").Click();
        Assert.Empty(cut.FindAll(".mr-locked"));
        cut.Find(".mhc-switch").Change(true);
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".mr-locked")));
        Assert.Contains(api.Calls, c => c.Method == "PUT" && c.Path == $"/api/meeting-rooms/meetings/{MeetingId}/lock" && c.Body.Contains("true"));
    }

    [Fact]
    public void Someone_else_sees_Locked_from_the_metadata_and_gets_one_notice_and_no_host_controls()
    {
        using var ctx = Ctx(new Api());
        var state = ctx.Services.GetRequiredService<MeetingRoomState>();
        var notices = new List<string>();
        state.Notice += (code, _) => notices.Add(code);
        state.SetForTest(new("kalosi", "Kalosi", "hall-kalosi", "wss://x", "t", true, Me.ToString()));
        var open = $$$"""{"booking":{"meetingId":"{{{MeetingId}}}","organizerId":"{{{Org}}}","endAt":"{{{DateTime.UtcNow.AddHours(1):o}}}"}}""";
        var locked = open[..^2] + $$$""","locked":{"at":"{{{DateTime.UtcNow:o}}}","by":"Rina Kusuma"}""" + "}}";
        state.OnRoomMetadata(open);
        var cut = ctx.Render<MeetingRoomOverlay>();
        state.OnRoomMetadata(locked);
        state.OnRoomMetadata(locked);
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".mr-locked")));
        Assert.Equal(["room_locked"], notices);
        cut.Find("button.mr-people-btn").Click();
        Assert.Empty(cut.FindAll(".mhc"));
        state.OnRoomMetadata(open);
        Assert.Equal(["room_locked", "room_unlocked"], notices);
    }
}
