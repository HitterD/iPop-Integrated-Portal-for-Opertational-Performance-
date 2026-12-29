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
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var line = $"{r.RequestUri!.AbsolutePath} {(r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct))}";
            lock (Sent) Sent.Add(line);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    private sealed record Kit(BunitContext Ctx, CallState Calls, NotificationState Notifs, Api Api) : IDisposable { public void Dispose() => Ctx.Dispose(); }

    private static Kit Make()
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
        var notifs = new NotificationState(auth, http, toasts, js);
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
        Assert.Single(k.Ctx.JSInterop.Invocations["ipopAudio.playRingtone"]);

        cut.Find(".callx-accept").Click();
        cut.WaitForAssertion(() => Assert.EndsWith($"/calls?tab=scheduled&meeting={Meeting}&join=1", k.Ctx.Services.GetRequiredService<NavigationManager>().Uri));
        Assert.Empty(cut.FindAll(".callx-incoming"));
        Assert.Single(k.Ctx.JSInterop.Invocations["ipopAudio.stopAudioTones"]);
        Assert.Contains(k.Api.Sent, s => s.StartsWith($"/api/meeting-rooms/meetings/{Meeting}/ring/answer") && s.Contains("join"));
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

    private static NotificationDeliveryState Invited() => new(Guid.NewGuid(), Guid.NewGuid(), "sent", "in_app", 1, DateTime.UtcNow, null, null,
        "Meeting invite: Weekly sync", "Yudi invited you", "meeting.invited", "normal", $"/calls?tab=scheduled&meeting={Meeting}");
}
