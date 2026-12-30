using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using IPop.Application.Calls;
using IPop.Web.Components.Calls;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The client side of "NIK is admin-only": with the server sending no NIK for other people, Recents still calls back,
/// opens chat and profile by user id, draws the photo from its opaque id, the call window still finds "me" and the
/// speaker by user id, and Add person invites by user id.
[Collection("AvatarPhotos")]
public class CallsNikPrivacyUiTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly Guid Me = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Peer = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private const string Photo = "3f0c1a52-55e8-4e3c-9d0b-5f1d2b3a4c5d";

    [Fact]
    public void Recents_calls_back_and_links_chat_and_profile_by_user_id_without_a_NIK()
    {
        var api = new Api();
        api.Json["/api/calls/history"] = new CallHistoryPage(
            [new CallHistoryDto(Guid.NewGuid(), "incoming", "completed", 42, DateTime.UtcNow.AddMinutes(-9), DateTime.UtcNow.AddMinutes(-8),
                "Budi Santoso", PeerNik: null, PeerUserId: Peer, PeerPhotoId: Photo)], 1, 1, 50);
        using var ctx = Context(api, out var calls);
        string? placed = null;
        calls.PracticeCall = key => { placed = key; return true; };
        var links = ctx.Services.GetRequiredService<PeopleLinks>();
        var cut = ctx.Render<Calls>();

        var row = cut.WaitForElement(".calls-history-row");
        Assert.Contains($"/api/photos/{Photo}", row.QuerySelector(".calls-history-av")!.GetAttribute("style"));
        var call = row.QuerySelector(".calls-row-actions button")!;
        Assert.False(call.HasAttribute("disabled"));
        call.Click();
        Assert.Equal(Peer.ToString(), placed);
        Assert.Equal(Peer, links.UserId(Token(row.QuerySelector(".calls-row-actions a")!.GetAttribute("href")!)));

        row.Click();
        var detail = cut.WaitForElement(".calls-detail-actions");
        var profile = detail.QuerySelectorAll("a").Single(a => a.TextContent.Contains("Profile"));
        Assert.Equal(Peer, links.UserId(profile.GetAttribute("href")!.Split('/').Last()));
        Assert.Contains("1 calls", cut.Find(".calls-contact-history").TextContent);
        placed = null;
        detail.QuerySelector("button")!.Click();
        Assert.Equal(Peer.ToString(), placed);

        // The full-size photo viewer now opens for a non-admin too: the photo is looked up by user id.
        cut.Find(".calls-detail-avatar").Click();
        var viewer = ctx.Services.GetRequiredService<PhotoViewerState>();
        Assert.True(viewer.IsOpen);
        Assert.Contains($"/api/photos/{Photo}/large", viewer.Url);
    }

    [Fact]
    public void Meeting_detail_draws_people_and_links_the_host_by_user_id()
    {
        using var ctx = Context(new Api(), out _);
        var links = ctx.Services.GetRequiredService<PeopleLinks>();
        var start = DateTime.UtcNow.AddHours(2);
        var info = new IPop.Web.Models.MeetingInfo(Guid.NewGuid(), "Weekly ICT", start, start.AddHours(1), null, "Online", null, Peer, "Budi Santoso", "",
            "aktif", [new(Peer, "Budi Santoso", "", true, "accept", null), new(Me, "Bagas Tyo", "NIK990001", true, "accept", null)],
            2, 0, 0, 0, "accept", null, "meeting-x", null, 10, null, "voice");
        var cut = ctx.Render<IPop.Web.Components.Meetings.MeetingDetail>(p => p.Add(c => c.Model, IPop.Web.Components.Meetings.MeetingDetailModel.FromMeeting(info, Me)));

        Assert.Contains(cut.FindAll(".pav, [class*='avatar'], span[style]"), e => (e.GetAttribute("style") ?? "").Contains($"/api/photos/{Photo}"));
        var host = cut.FindAll("a").First(a => a.TextContent.Contains("Message host"));
        Assert.Equal(Peer.ToString(), links.UserId(host.GetAttribute("href")!.Split("p=").Last()).ToString());
    }

    [Fact]
    public void Favorites_load_by_user_id_and_call_by_user_id()
    {
        var api = new Api();
        api.Json["/api/directory/favorites"] = new[] { Peer.ToString() };
        api.Json["/api/chat/users/"] = new DirectoryEmployeeDto("NIK-LEGACY", "Budi Santoso", null, null, null, null, null, null, "budi@x", null, null, "on", UserId: Peer);
        using var ctx = Context(api, out var calls);
        string? placed = null;
        calls.PracticeCall = key => { placed = key; return true; };
        var cut = ctx.Render<Calls>();

        cut.WaitForElement(".calls-favorites button").Click();

        Assert.Contains(api.Gets, u => u == "/api/directory/favorites?by=id");
        Assert.Contains(api.Gets, u => u == $"/api/chat/users/{Peer}");
        Assert.Equal(Peer.ToString(), placed);
    }

    [Fact]
    public void Callee_link_with_a_user_id_calls_that_user_id()
    {
        var api = new Api();
        api.Json["/api/chat/users/"] = new DirectoryEmployeeDto("NIK-LEGACY", "Budi Santoso", null, null, null, null, null, null, "budi@x", null, null, "on", UserId: Peer);
        using var ctx = Context(api, out var calls);
        string? placed = null;
        calls.PracticeCall = key => { placed = key; return true; };
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo($"/calls?callee={Peer}");
        var cut = ctx.Render<Calls>();

        cut.WaitForElement(".cx-callbtn:not([disabled])").Click();
        Assert.Equal(Peer.ToString(), placed);
    }

    [Fact]
    public void Group_call_window_finds_me_and_the_speaker_by_user_id_when_no_NIK_is_sent()
    {
        using var ctx = Context(new Api(), out var calls);
        var room = new CallRoomDto(Guid.NewGuid(), CallKind.Group, CallStatus.Active, null, Me, DateTime.UtcNow, DateTime.UtcNow, null, null,
            [new CallParticipantDto(Me, "NIK990001", "Bagas Tyo", CallParticipantStatus.Accepted, false, false, null),
             new CallParticipantDto(Peer, "", "Budi Santoso", CallParticipantStatus.Accepted, false, false, null, PhotoId: Photo)],
            ChatRoomId: Guid.NewGuid(), Title: "ICT");
        typeof(CallState).GetProperty(nameof(CallState.Current))!.SetValue(calls, room);
        typeof(CallState).GetField("_groupMedia", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(calls, new Dictionary<string, GroupMediaParticipant> { [Peer.ToString()] = new(Peer.ToString(), "Budi Santoso", false, true, false, 0.8) });

        var cut = ctx.Render<GlobalCallOverlay>();

        var tiles = cut.FindAll(".callx-tile");
        Assert.Equal("You", tiles.Single(t => t.GetAttribute("data-uid") == Me.ToString()).QuerySelector(".callx-tile-name")!.TextContent);
        var peer = tiles.Single(t => t.GetAttribute("data-uid") == Peer.ToString());
        Assert.Contains("is-speaking", peer.ClassName);
        Assert.Contains($"/api/photos/{Photo}", peer.QuerySelector(".callx-avatar")!.GetAttribute("style"));
        Assert.DoesNotContain("data-nik", cut.Markup);
    }

    [Fact]
    public void Add_person_invites_by_user_id()
    {
        var api = new Api();
        api.Json["/api/directory/member-search"] = new[] { new MemberSearchRow("NIK-X", "Citra Dewi", null, "ICT", Peer) };
        api.Json["/api/calls/"] = null;   // invite: 404 is fine, only the request body is checked
        using var ctx = Context(api, out var calls);
        var room = new CallRoomDto(Guid.NewGuid(), CallKind.User, CallStatus.Active, null, Me, DateTime.UtcNow, DateTime.UtcNow, null, null,
            [new CallParticipantDto(Me, "NIK990001", "Bagas Tyo", CallParticipantStatus.Accepted, false, false, null)]);
        typeof(CallState).GetProperty(nameof(CallState.Current))!.SetValue(calls, room);
        var cut = ctx.Render<CallAddPerson>();

        cut.Find("input").Input("Citra");
        cut.WaitForElement(".callx-add-opt").Click();

        cut.WaitForAssertion(() => Assert.Contains(api.Posts, p => p.Path == $"/api/calls/{room.Id}/invite" && p.Body.Contains($"\"{Peer}\"")));
    }

    /// BIGIS 1070: after ringing someone the search is empty and the cursor is back in it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Add_person_clears_the_search_only_when_the_invite_went_through(bool ok)
    {
        var api = new Api { PostStatus = ok ? HttpStatusCode.OK : HttpStatusCode.Conflict };
        api.Json["/api/directory/member-search"] = new[] { new MemberSearchRow("NIK-X", "Citra Dewi", null, "ICT", Peer) };
        using var ctx = Context(api, out var calls);
        var room = new CallRoomDto(Guid.NewGuid(), CallKind.User, CallStatus.Active, null, Me, DateTime.UtcNow, DateTime.UtcNow, null, null,
            [new CallParticipantDto(Me, "NIK990001", "Bagas Tyo", CallParticipantStatus.Accepted, false, false, null)]);
        typeof(CallState).GetProperty(nameof(CallState.Current))!.SetValue(calls, room);
        var cut = ctx.Render<CallAddPerson>();
        int Focuses() => ctx.JSInterop.Invocations["Blazor._internal.domWrapper.focus"].Count;

        cut.Find("input").Input("Citra");
        cut.WaitForElement(".callx-add-opt");
        var focused = Focuses();
        cut.Find(".callx-add-opt").Click();

        cut.WaitForAssertion(() => Assert.Equal(focused + 1, Focuses()));
        Assert.Equal(ok ? "" : "Citra", cut.Find("input").GetAttribute("value"));
        Assert.Equal(ok ? 0 : 1, cut.FindAll(".callx-add-opt").Count);
    }

    [Fact]
    public void Recents_row_with_only_a_NIK_still_calls_back_but_has_no_chat_link()
    {
        // An older server sends PeerNik without PeerUserId: Call keeps working (POST /api/calls takes a NIK),
        // Chat and Profile need a user id, so they are not offered.
        var api = new Api();
        api.Json["/api/calls/history"] = new CallHistoryPage(
            [new CallHistoryDto(Guid.NewGuid(), "incoming", "completed", 42, DateTime.UtcNow.AddMinutes(-9), DateTime.UtcNow.AddMinutes(-8),
                "Budi Santoso", PeerNik: "NIK778899", PeerUserId: null, PeerPhotoId: null)], 1, 1, 50);
        using var ctx = Context(api, out var calls);
        string? placed = null;
        calls.PracticeCall = key => { placed = key; return true; };
        var cut = ctx.Render<Calls>();

        var row = cut.WaitForElement(".calls-history-row");
        Assert.Empty(row.QuerySelectorAll(".calls-row-actions a"));
        row.QuerySelector(".calls-row-actions button")!.Click();
        Assert.Equal("NIK778899", placed);
    }

    private static string Token(string href) => href[(href.IndexOf("p=", StringComparison.Ordinal) + 2)..];

    private static BunitContext Context(Api api, out CallState calls)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.Setup<bool>("ipop.mobile.isMobile").SetResult(false);
        var http = new HttpClient(api, disposeHandler: false) { BaseAddress = new Uri("http://localhost/") };
        var js = ctx.JSInterop.JSRuntime;
        var auth = new AuthState(http, js);
        typeof(AuthState).GetProperty(nameof(AuthState.Me))!.SetValue(auth,
            new DirectoryEmployeeDto("NIK990001", "Bagas Tyo", null, null, null, null, null, null, "me@x", null, null, "on", UserId: Me));
        var toasts = new ToastService();
        calls = new CallState(auth, http, js);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(calls);
        ctx.Services.AddSingleton(new NotificationState(auth, http, toasts, js));
        ctx.Services.AddSingleton(new BadgeState(auth));
        ctx.Services.AddSingleton(new ConfirmService());
        ctx.Services.AddSingleton<PeopleLinks>();
        ctx.Services.AddSingleton<CalendarLinks>();
        ctx.Services.AddSingleton(new InviteApi(auth));
        ctx.Services.AddSingleton(new MeetingDraftHandoff());
        ctx.Services.AddSingleton(new PhoneState(js));
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddScoped<OverlayStack>();
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("/calls");
        // The avatar map is keyed by user id (/api/photos?by=id): no NIK anywhere.
        IPop.Web.Models.AvatarPhotos.Set(new Uri("http://localhost/"), new Dictionary<string, string> { [Peer.ToString("D")] = Photo });
        return ctx;
    }

    /// GET answers by path prefix from Json (null value = 404); every POST is recorded.
    private sealed class Api : HttpMessageHandler
    {
        public Dictionary<string, object?> Json { get; } = [];
        public List<(string Path, string Body)> Posts { get; } = [];
        public List<string> Gets { get; } = [];
        public HttpStatusCode PostStatus { get; set; } = HttpStatusCode.NotFound;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post)
            {
                var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
                lock (Posts) Posts.Add((path, body));
                return new HttpResponseMessage(PostStatus) { Content = new StringContent("null", Encoding.UTF8, "application/json") };
            }
            lock (Gets) Gets.Add(request.RequestUri.PathAndQuery);
            var hit = Json.FirstOrDefault(kv => path.StartsWith(kv.Key, StringComparison.Ordinal));
            return hit.Value is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(hit.Value, Web), Encoding.UTF8, "application/json") };
        }
    }
}
