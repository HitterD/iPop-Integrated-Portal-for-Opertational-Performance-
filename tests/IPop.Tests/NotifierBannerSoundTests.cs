using System.Net;
using System.Net.Http.Json;
using Bunit;
using Microsoft.Extensions.Time.Testing;
using IPop.Application.Chat;
using IPop.Application.Notifications;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// BIGIS 71: with the iPop Notifier running on the same PC, iPop's own banner still appears but stays silent (the
/// Notifier plays the sound); on any other PC, or when the Notifier is off, nothing changes.
public class NotifierBannerSoundTests
{
    /// The iPop API stand-in. With <paramref name="gated"/> the answer waits until <see cref="Release"/> is called, so a
    /// test decides when the probe's answer arrives (no sleeping).
    private sealed class Api(bool thisPcOnline, bool gated = false) : HttpMessageHandler
    {
        private readonly TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstCall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int MeCalls { get; private set; }
        public void Release() => gate.TrySetResult();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.RequestUri!.AbsolutePath != "/api/notifier/me") return new HttpResponseMessage(HttpStatusCode.NotFound);
            MeCalls++;
            FirstCall.TrySetResult();
            if (gated) await gate.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new { ictTools = false, onlinePcs = new[] { "LOGISTIC33" }, thisPcOnline }) };
        }
    }

    private static (BunitContext Ctx, NotificationState State, Api Api, FakeTimeProvider Time) Make(bool thisPcOnline, bool gated = false)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var api = new Api(thisPcOnline, gated);
        var time = new FakeTimeProvider();
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        return (ctx, new NotificationState(auth, http, new ToastService(), ctx.JSInterop.JSRuntime, time), api, time);
    }

    private static NotificationDeliveryState Mail() => new(Guid.NewGuid(), Guid.NewGuid(), "delivered", "signalr", 1, DateTime.UtcNow,
        null, null, "New mail from Budi", "Tolong cek lampiran", "mail.new", "normal", $"/mail?mailId={Guid.NewGuid()}", Guid.NewGuid());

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
        var (ctx, s, _, _) = Make(thisPcOnline: true);
        using var _ = ctx;
        await s.RefreshNotifierPresenceAsync();

        s.OnNotificationReceived(Mail());
        s.OnNotificationReceived(Mention());
        s.ShowChatMessage(Chat(), "/home");

        Assert.Single(s.ActiveBanners);
        Assert.Empty(s.ChatPopups); // BIGIS #162: web chat popup suppressed when Notifier is active on same PC
        Assert.False(Sounded(ctx));
    }

    [Fact]
    public async Task No_notifier_on_this_pc_still_plays_the_sound()
    {
        var (ctx, s, _, _) = Make(thisPcOnline: false);
        using var _ = ctx;
        await s.RefreshNotifierPresenceAsync();

        s.OnNotificationReceived(Mail());
        s.OnNotificationReceived(Mention());

        Assert.Single(s.ActiveBanners);
        Assert.Single(s.ChatPopups);
        Assert.True(Sounded(ctx));
    }

    [Theory]
    [InlineData("none", false)]   // a KPI mail
    [InlineData("normal", true)]
    [InlineData("long", true)]
    [InlineData(null, true)]
    public async Task A_notification_sent_with_sound_none_shows_its_banner_without_a_sound(string? sound, bool heard)
    {
        var (ctx, s, _, _) = Make(thisPcOnline: false);
        using var _ = ctx;
        await s.RefreshNotifierPresenceAsync();

        s.OnNotificationReceived(Mail() with { Sound = sound });

        Assert.Single(s.ActiveBanners);
        Assert.Equal(1, s.UnreadCount);
        Assert.Equal(heard, Sounded(ctx));
    }

    [Fact]
    public async Task A_fresh_answer_is_not_asked_again_at_once_but_a_stale_one_is()
    {
        var (ctx, s, api, time) = Make(thisPcOnline: true);
        using var _ = ctx;

        s.OnNotificationReceived(Mail()); // never asked yet: asks in the background
        await api.FirstCall.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await s.PendingSound;
        s.OnNotificationReceived(Mail());
        s.OnNotificationReceived(Mail());
        Assert.Equal(1, api.MeCalls);

        time.Advance(NotifierHereProbe.MaxAge + TimeSpan.FromSeconds(1));
        await s.RefreshNotifierPresenceAsync();   // (the next notification would start exactly this read)
        Assert.Equal(2, api.MeCalls);
    }

    [Fact]
    public async Task The_first_notification_after_page_load_waits_for_the_probe_so_it_does_not_double_the_sound()
    {
        var (ctx, s, api, _) = Make(thisPcOnline: true, gated: true);
        using var _ = ctx;
        s.OnNotificationReceived(Mail());     // probe asked, answer not here yet
        Assert.Single(s.ActiveBanners);       // the non-chat banner is not delayed
        Assert.False(Sounded(ctx));           // the sound is on hold
        api.Release();                        // the answer: "the Notifier is here"
        await s.PendingSound;
        Assert.False(Sounded(ctx));
    }

    [Fact]
    public async Task The_first_notification_still_sounds_once_the_probe_says_no_notifier()
    {
        var (ctx, s, api, _) = Make(thisPcOnline: false, gated: true);
        using var _ = ctx;
        s.OnNotificationReceived(Mail());
        Assert.False(Sounded(ctx));
        api.Release();
        await s.PendingSound;
        Assert.True(Sounded(ctx));
    }

    [Fact]
    public async Task A_probe_that_does_not_answer_within_one_second_lets_the_sound_play()
    {
        var (ctx, s, _, time) = Make(thisPcOnline: true, gated: true); // the answer never comes
        using var _ = ctx;
        s.OnNotificationReceived(Mail());
        Assert.False(Sounded(ctx));
        time.Advance(TimeSpan.FromSeconds(1));
        await s.PendingSound;
        Assert.True(Sounded(ctx));
    }
}
