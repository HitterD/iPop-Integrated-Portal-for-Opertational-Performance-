using System.Net;
using Bunit;
using IPop.Application.MeetingRooms;
using IPop.Application.Notifications;
using IPop.Web.Components.Calls;
using IPop.Web.Components.Notifications;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The ring card: Join goes to the meeting's own link, Decline answers, a missed ring leaves the banner that waited for it.
[Collection("AvatarPhotos")]
public class MeetingRingCardTests
{
    private static readonly Guid Meeting = Guid.Parse("77777777-7777-4777-8777-777777777777");

    private sealed class Api : HttpMessageHandler
    {
        public List<string> Sent { get; } = [];
        /// What /meetings/{id}/open says; null = the server does not answer properly.
        public Func<Guid, (HttpStatusCode, MeetingLinkDto?)>? Open { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var line = $"{r.RequestUri!.AbsolutePath} {(r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct))}";
            lock (Sent) Sent.Add(line);
            if (r.RequestUri.AbsolutePath.EndsWith("/open") && Open is { } open)
            {
                var (code, link) = open(Guid.Parse(r.RequestUri.AbsolutePath.Split('/')[^2]));
                return new HttpResponseMessage(code) { Content = System.Net.Http.Json.JsonContent.Create(link) };
            }
            if (r.RequestUri.AbsolutePath == "/api/notifier/me" && NotifierHere is { } pc)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(new { thisPcOnline = true, thisPcRingDevices = new[] { pc } }) };
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        /// The Notifier on this PC that tells when it sounds.
        public Guid? NotifierHere { get; set; }
    }

    private sealed record Kit(BunitContext Ctx, CallState Calls, NotificationState Notifs, Api Api) : IDisposable { public void Dispose() => Ctx.Dispose(); }

    private static Kit Make(TimeProvider? time = null)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var api = new Api();
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var js = ctx.JSInterop.JSRuntime;
        var auth = new AuthState(http, js);
        var calls = new CallState(auth, http, js);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(calls);
        var toasts = new ToastService();
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddScoped<PhotoViewerState>();
        var notifs = new NotificationState(auth, http, toasts, js, time);
        ctx.Services.AddSingleton(notifs);
        return new Kit(ctx, calls, notifs, api);
    }

    private static MeetingRingDto Ring(double seconds = 30) => new(Guid.NewGuid(), Meeting, "Weekly sync", "kalosi", "Kalosi", Guid.NewGuid(), "Yudi Arta",
        DateTime.UtcNow, DateTime.UtcNow.AddSeconds(seconds), 3, seconds);

    [Fact]
    public async Task Join_stops_the_ring_tells_the_server_and_opens_the_meetings_own_link()
    {
        using var k = Make();
        var cut = k.Ctx.Render<MeetingRingCard>();
        Assert.Empty(cut.FindAll(".callx-incoming"));
        await cut.InvokeAsync(() => k.Calls.ShowMeetingRingAsync(Ring()));
        Assert.Contains("Yudi invites you to join now", cut.Find(".callx-incoming").TextContent);
        Assert.Contains("Kalosi · 3 people in the meeting", cut.Find(".callx-incoming").TextContent);
        cut.WaitForAssertion(() => Assert.Single(k.Ctx.JSInterop.Invocations["ipopAudio.playRingtone"]));

        cut.Find(".callx-accept").Click();
        cut.WaitForAssertion(() => Assert.EndsWith($"/calls?tab=scheduled&meeting={Meeting}&join=1", k.Ctx.Services.GetRequiredService<NavigationManager>().Uri));
        Assert.Empty(cut.FindAll(".callx-incoming"));
        Assert.Single(k.Ctx.JSInterop.Invocations["ipopAudio.stopAudioTones"]);
        Assert.Contains(k.Api.Sent, s => s.StartsWith($"/api/meeting-rooms/meetings/{Meeting}/ring/answer") && s.Contains("join"));
    }

    [Fact]
    public async Task While_the_Notifier_sounds_the_card_shows_without_a_sound_and_takes_over_when_that_fails()
    {
        using var k = Make();
        var pc = Guid.NewGuid();
        k.Api.NotifierHere = pc;
        var cut = k.Ctx.Render<MeetingRingCard>();
        var ring = Ring();
        await cut.InvokeAsync(() => k.Calls.ShowMeetingRingAsync(ring));
        await cut.InvokeAsync(() => k.Calls.OnMeetingRingSounding(new(ring.RingId, pc, true, null)));
        await Task.Delay(MeetingRingSound.Wait + TimeSpan.FromMilliseconds(300));
        Assert.NotNull(cut.Find(".callx-accept"));
        Assert.NotNull(cut.Find(".callx-decline"));
        Assert.Empty(k.Ctx.JSInterop.Invocations["ipopAudio.playRingtone"]);
        await cut.InvokeAsync(() => k.Calls.OnMeetingRingSounding(new(ring.RingId, pc, false, "failed")));
        cut.WaitForAssertion(() => Assert.Single(k.Ctx.JSInterop.Invocations["ipopAudio.playRingtone"]));
    }

    [Fact]
    public async Task Decline_answers_no_and_stays_on_the_page()
    {
        using var k = Make();
        var cut = k.Ctx.Render<MeetingRingCard>();
        await cut.InvokeAsync(() => k.Calls.ShowMeetingRingAsync(Ring()));
        cut.Find(".callx-decline").Click();
        cut.WaitForAssertion(() => Assert.Contains(k.Api.Sent, s => s.Contains("ring/answer") && s.Contains("decline")));
        Assert.Empty(cut.FindAll(".callx-incoming"));
        Assert.Equal("http://localhost/", k.Ctx.Services.GetRequiredService<NavigationManager>().Uri);
    }

    [Fact]
    public async Task Nobody_is_rung_out_of_a_meeting_room()
    {
        using var k = Make();
        k.Calls.InMeetingRoom = () => true;
        var cut = k.Ctx.Render<MeetingRingCard>();
        await cut.InvokeAsync(() => k.Calls.ShowMeetingRingAsync(Ring()));
        Assert.Empty(cut.FindAll(".callx-incoming"));
        Assert.Empty(k.Ctx.JSInterop.Invocations["ipopAudio.playRingtone"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_banner_waits_for_the_ring_and_shows_only_when_it_was_missed(bool missed)
    {
        using var k = Make();
        var cut = k.Ctx.Render<MeetingRingCard>();
        await cut.InvokeAsync(() => k.Calls.ShowMeetingRingAsync(Ring(missed ? 0.4 : 30)));
        await cut.InvokeAsync(() => k.Notifs.OnNotificationReceived(Invited()));
        Assert.Empty(k.Notifs.ActiveBanners);
        if (!missed) cut.Find(".callx-decline").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".callx-incoming")), TimeSpan.FromSeconds(5));
        if (missed) cut.WaitForAssertion(() => Assert.Equal((Meeting, true), (k.Notifs.ActiveBanners.Single().JoinMeeting, k.Notifs.ActiveBanners.Single().Stays)), TimeSpan.FromSeconds(5));
        else Assert.Empty(k.Notifs.ActiveBanners);
    }

    [Fact]
    public async Task The_banner_of_a_missed_ring_joins_the_meeting_and_an_ordinary_invitation_has_no_Join()
    {
        using var k = Make();
        var card = k.Ctx.Render<MeetingRingCard>();
        k.Ctx.ComponentFactories.AddStub<ChatPopupStack>();
        var banners = k.Ctx.Render<GlobalNotificationBanner>();
        await banners.InvokeAsync(() => k.Notifs.OnNotificationReceived(Invited()));
        Assert.Empty(banners.FindAll("[data-a=join]"));

        await card.InvokeAsync(() => k.Calls.ShowMeetingRingAsync(Ring(0.3)));
        await card.InvokeAsync(() => k.Notifs.OnNotificationReceived(Invited()));
        banners.WaitForAssertion(() => Assert.Equal("Join", Assert.Single(banners.FindAll("[data-a=join]")).TextContent.Trim()), TimeSpan.FromSeconds(5));
        await banners.InvokeAsync(() => banners.Find("[data-a=join]").Click());
        banners.WaitForAssertion(() => Assert.EndsWith($"/calls?tab=scheduled&meeting={Meeting}&join=1", k.Ctx.Services.GetRequiredService<NavigationManager>().Uri));
        banners.WaitForAssertion(() => Assert.Empty(banners.FindAll("[data-a=join]")));
    }

    [Fact]
    public async Task A_ring_for_another_meeting_takes_the_card_and_the_first_one_counts_as_missed()
    {
        using var k = Make();
        var closed = new List<(Guid, string)>();
        k.Calls.MeetingRingClosed += (r, why) => closed.Add((r.MeetingId, why));
        var cut = k.Ctx.Render<MeetingRingCard>();
        await cut.InvokeAsync(() => k.Calls.ShowMeetingRingAsync(Ring()));
        await cut.InvokeAsync(() => k.Notifs.OnNotificationReceived(Invited()));
        await cut.InvokeAsync(() => k.Calls.ShowMeetingRingAsync(Ring() with { MeetingId = Guid.NewGuid(), Title = "Budget talk" }));
        Assert.Contains("Budget talk", cut.Find(".callx-incoming").TextContent);
        Assert.Equal([(Meeting, "missed")], closed);
        cut.WaitForAssertion(() => Assert.Equal(Meeting, k.Notifs.ActiveBanners.Single().JoinMeeting));
        Assert.Equal(2, k.Ctx.JSInterop.Invocations["ipopAudio.playRingtone"].Count);
    }

    private static MeetingLinkDto Link(string state, DateTime endAt) => new(Meeting, "123456789", "kalosi", "Kalosi", "Weekly sync", endAt.AddHours(-1), endAt,
        Guid.NewGuid(), "Yudi Arta", state, endAt.AddMinutes(-70), [], 2, 20, false);

    /// A missed ring's banner on screen; the meeting is running until <paramref name="endAt"/>.
    private static async Task<IRenderedComponent<MeetingRingCard>> MissedAsync(Kit k, DateTime endAt)
    {
        k.Api.Open ??= _ => (HttpStatusCode.OK, Link(MeetingLinkState.Ready, endAt));
        var cut = k.Ctx.Render<MeetingRingCard>();
        await MissAsync(k, cut);
        return cut;
    }

    private static async Task MissAsync(Kit k, IRenderedComponent<MeetingRingCard> cut, Guid? meeting = null)
    {
        var before = Opens(k);
        await cut.InvokeAsync(() => k.Calls.ShowMeetingRingAsync(Ring(0.2) with { MeetingId = meeting ?? Meeting }));
        await cut.InvokeAsync(() => k.Notifs.OnNotificationReceived(Invited()));
        cut.WaitForAssertion(() => Assert.True(Opens(k) > before), TimeSpan.FromSeconds(5));
    }

    private static int Opens(Kit k) { lock (k.Api.Sent) return k.Api.Sent.Count(s => s.Contains("/open ")); }

    [Theory]
    [InlineData(HttpStatusCode.OK, MeetingLinkState.Cancelled, false)]
    [InlineData(HttpStatusCode.OK, MeetingLinkState.Ended, false)]
    [InlineData(HttpStatusCode.OK, MeetingLinkState.Early, false)]      // moved to later: nothing to join now
    [InlineData(HttpStatusCode.Forbidden, null, false)]                 // taken off it
    [InlineData(HttpStatusCode.NotFound, null, false)]
    [InlineData(HttpStatusCode.OK, MeetingLinkState.Ready, true)]       // only its title changed
    [InlineData(HttpStatusCode.InternalServerError, null, true)]
    public async Task A_changed_meeting_closes_the_missed_banner_when_it_cannot_be_joined_any_more(HttpStatusCode code, string? state, bool stays)
    {
        using var k = Make();
        var end = DateTime.UtcNow.AddHours(1);
        var cut = await MissedAsync(k, end);
        Assert.Single(k.Notifs.ActiveBanners);
        k.Api.Open = _ => (code, state is null ? null : Link(state, end));
        var asked = Opens(k);
        await cut.InvokeAsync(() => k.Notifs.RecheckMissedRings(Guid.NewGuid()));   // another meeting
        Assert.Equal(asked, Opens(k));
        await cut.InvokeAsync(() => k.Notifs.RecheckMissedRings(Meeting));
        cut.WaitForAssertion(() => Assert.Equal(asked + 1, Opens(k)));
        if (!stays) { cut.WaitForAssertion(() => Assert.Empty(k.Notifs.ActiveBanners)); return; }
        await Task.Delay(100);
        Assert.Single(k.Notifs.ActiveBanners);
    }

    [Fact]
    public async Task The_missed_banner_goes_when_the_meeting_ends_by_itself_and_waits_while_people_stay_longer()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        using var k = Make(clock);
        var end = clock.GetUtcNow().UtcDateTime.AddMinutes(20);
        var cut = await MissedAsync(k, end);
        await Task.Delay(50);
        clock.Advance(TimeSpan.FromMinutes(21));                     // past its end, people still inside
        cut.WaitForAssertion(() => Assert.Equal(2, Opens(k)));
        await Task.Delay(50);
        Assert.Single(k.Notifs.ActiveBanners);
        k.Api.Open = _ => (HttpStatusCode.OK, Link(MeetingLinkState.Ended, end));
        clock.Advance(TimeSpan.FromMinutes(1));
        cut.WaitForAssertion(() => Assert.Empty(k.Notifs.ActiveBanners));
    }

    [Fact]
    public async Task A_changed_series_names_no_meeting_so_the_ring_and_the_missed_banner_both_ask_again()
    {
        using var k = Make();
        var cut = await MissedAsync(k, DateTime.UtcNow.AddHours(1));
        k.Api.Open = _ => (HttpStatusCode.OK, Link(MeetingLinkState.Cancelled, DateTime.UtcNow.AddHours(1)));
        await cut.InvokeAsync(() => k.Notifs.RecheckMissedRings(Guid.Empty));
        cut.WaitForAssertion(() => Assert.Empty(k.Notifs.ActiveBanners));

        await cut.InvokeAsync(() => k.Calls.ShowMeetingRingAsync(Ring()));
        await cut.InvokeAsync(() => k.Calls.OnMeetingChanged(Guid.NewGuid()));
        Assert.DoesNotContain(k.Api.Sent, s => s.StartsWith("/api/meeting-rooms/rings"));
        await cut.InvokeAsync(() => k.Calls.OnMeetingChanged(Guid.Empty));
        cut.WaitForAssertion(() => Assert.Contains(k.Api.Sent, s => s.StartsWith("/api/meeting-rooms/rings")));
    }

    [Theory]
    [InlineData("detail")]
    [InlineData("other device")]
    public async Task Opening_or_joining_the_meeting_closes_its_missed_banner(string how)
    {
        using var k = Make();
        var cut = await MissedAsync(k, DateTime.UtcNow.AddHours(1));
        await cut.InvokeAsync(() => k.Calls.OnMeetingRingEndedAsync(new(Guid.Empty, Guid.NewGuid(), "joined")));
        await cut.InvokeAsync(() => k.Notifs.MarkReadByTargetAsync("meeting", Guid.NewGuid()));
        Assert.Single(k.Notifs.ActiveBanners);
        await cut.InvokeAsync(() => how == "detail" ? k.Notifs.MarkReadByTargetAsync("meeting", Meeting)
            : k.Calls.OnMeetingRingEndedAsync(new(Guid.Empty, Meeting, "joined")));
        cut.WaitForAssertion(() => Assert.Empty(k.Notifs.ActiveBanners));
    }

    [Fact]
    public async Task Two_missed_rings_of_one_meeting_leave_one_banner_and_two_meetings_leave_two()
    {
        using var k = Make();
        var cut = await MissedAsync(k, DateTime.UtcNow.AddHours(1));
        await MissAsync(k, cut);
        Assert.Single(k.Notifs.ActiveBanners);
        var other = Guid.NewGuid();
        await MissAsync(k, cut, other);
        Assert.Equal([Meeting, other], k.Notifs.ActiveBanners.Select(b => b.JoinMeeting!.Value));
    }

    private static NotificationDeliveryState Invited() => new(Guid.NewGuid(), Guid.NewGuid(), "sent", "in_app", 1, DateTime.UtcNow, null, null,
        "Meeting invite: Weekly sync", "Yudi invited you", "meeting.invited", "normal", $"/calls?tab=scheduled&meeting={Meeting}");
}
