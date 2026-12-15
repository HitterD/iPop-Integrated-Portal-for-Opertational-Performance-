using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Application.Chat;
using IPop.Application.Notifications;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// BIGIS 71: with the iPop Notifier running on the same PC, iPop's own banner still appears but stays silent (the
/// Notifier plays the sound); on any other PC, or when the Notifier is off, nothing changes.
public class NotifierBannerSoundTests
{
    private sealed class Api(bool thisPcOnline) : HttpMessageHandler
    {
        public int MeCalls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.RequestUri!.AbsolutePath == "/api/notifier/me")
            {
                MeCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = JsonContent.Create(new { ictTools = false, onlinePcs = new[] { "LOGISTIC33" }, thisPcOnline }) });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static (BunitContext Ctx, NotificationState State, Api Api) Make(bool thisPcOnline)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var api = new Api(thisPcOnline);
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        return (ctx, new NotificationState(auth, http, new ToastService(), ctx.JSInterop.JSRuntime), api);
    }

    private static NotificationDeliveryState Mention() => new(Guid.NewGuid(), Guid.NewGuid(), "delivered", "signalr", 1, DateTime.UtcNow,
        null, null, "Mention in Tim IT", "Budi: tolong cek", "chat.mention", "high", $"/chat/{Guid.NewGuid()}", Guid.NewGuid());

    private static IncomingChatMessage Chat()
    {
        var room = Guid.NewGuid();
        var m = new MessageDto(Guid.NewGuid(), room, Guid.NewGuid(), "Budi", "U2", "text", "Halo", DateTime.UtcNow, null, false,
            null, null, null, null, 0, null, [], [], [], false, Guid.NewGuid());
        var r = new RoomListDto(room, "group", "Tim Ops", null, null, null, null, 0, false, false, false, null, false, false, null);
        return new IncomingChatMessage(m, r, false, false, false);
    }

    private static bool Sounded(BunitContext ctx) => ctx.JSInterop.Invocations.Any(i => i.Identifier == "ipopSound.playFor");

    [Fact]
    public async Task Notifier_on_this_pc_keeps_the_banner_but_not_the_sound()
    {
        var (ctx, s, _) = Make(thisPcOnline: true);
        using var _ = ctx;
        await s.RefreshNotifierPresenceAsync();

        s.OnNotificationReceived(Mention());
        s.ShowChatMessage(Chat(), "/home");

        Assert.Equal(2, s.ActiveBanners.Count);
        Assert.False(Sounded(ctx));
    }

    [Fact]
    public async Task No_notifier_on_this_pc_still_plays_the_sound()
    {
        var (ctx, s, _) = Make(thisPcOnline: false);
        using var _ = ctx;
        await s.RefreshNotifierPresenceAsync();

        s.OnNotificationReceived(Mention());

        Assert.Single(s.ActiveBanners);
        Assert.True(Sounded(ctx));
    }

    [Fact]
    public void A_fresh_answer_is_not_asked_again_at_once()
    {
        var (ctx, s, api) = Make(thisPcOnline: true);
        using var _ = ctx;

        s.OnNotificationReceived(Mention()); // never asked yet: asks in the background
        SpinWait.SpinUntil(() => api.MeCalls == 1, TimeSpan.FromSeconds(5));
        s.OnNotificationReceived(Mention());
        s.OnNotificationReceived(Mention());
        Assert.Equal(1, api.MeCalls);
    }

    [Fact]
    public void The_first_notification_after_page_load_waits_for_the_probe_so_it_does_not_double_the_sound()
    {
        var (ctx, s, _) = Make(thisPcOnline: true);
        using var _ = ctx;
        s.OnNotificationReceived(Mention()); // probe never ran yet
        Assert.Single(s.ActiveBanners);       // the banner is not delayed
        Thread.Sleep(1500);                   // longer than the 1 s wait
        Assert.False(Sounded(ctx));           // the answer said "Notifier is here": silent
    }

    [Fact]
    public void The_first_notification_still_sounds_once_the_probe_says_no_notifier()
    {
        var (ctx, s, _) = Make(thisPcOnline: false);
        using var _ = ctx;
        s.OnNotificationReceived(Mention());
        Assert.True(SpinWait.SpinUntil(() => Sounded(ctx), TimeSpan.FromSeconds(3)));
    }
}
