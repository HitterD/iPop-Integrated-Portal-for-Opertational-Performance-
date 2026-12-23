using Bunit;
using IPop.Application.Notifications;
using IPop.Web.Components.Notifications;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The 08:00 / 13:00 summary in an open web tab: one banner, counts only, silent, until closed.
public class NotificationDigestBannerTests
{
    private static readonly NotificationDigest Morning = new(DateTime.UtcNow, 12, new Dictionary<string, int> { ["mail"] = 5, ["chat"] = 4, ["tickets"] = 3 });

    private static (BunitContext Ctx, NotificationState Notifs) Start(bool pageShows)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.Setup<bool>("ipopPush.pageShowsSummary").SetResult(pageShows);
        var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        var toasts = new ToastService();
        var notifs = new NotificationState(auth, http, toasts, ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(notifs);
        ctx.Services.AddSingleton(new ChatState(auth, http, null, ctx.JSInterop.JSRuntime));   // the chat card sits under the banners
        return (ctx, notifs);
    }

    [Fact]
    public async Task One_silent_banner_with_counts_that_stays_and_a_newer_one_takes_its_place()
    {
        var (ctx, notifs) = Start(pageShows: true);
        using var _ctx = ctx;
        await notifs.OnDigestAsync(Morning);
        await notifs.OnDigestAsync(Morning with { Total = 1, ByCategory = new Dictionary<string, int> { ["news"] = 1 } });

        var banner = Assert.Single(notifs.ActiveBanners);
        Assert.True(banner.Stays);
        Assert.Equal(("1 notification while pop-ups were quiet", "News & Memos 1"), (banner.Item.Title, banner.Item.Body));
        Assert.Empty(ctx.JSInterop.Invocations["ipopSound.playFor"]);
        Assert.Empty(ctx.JSInterop.Invocations["ipopSound.play"]);
    }

    [Fact]
    public async Task Where_the_push_shows_it_the_page_does_not()
    {
        var (ctx, notifs) = Start(pageShows: false);
        using var _ctx = ctx;
        await notifs.OnDigestAsync(Morning);
        Assert.Empty(notifs.ActiveBanners);
    }

    [Fact]
    public async Task A_click_opens_the_notification_centre_and_takes_the_banner_off()
    {
        var (ctx, notifs) = Start(pageShows: true);
        using var _ctx = ctx;
        await notifs.OnDigestAsync(Morning);
        var cut = ctx.Render<GlobalNotificationBanner>();
        var shown = cut.Find(".apple-banner");
        Assert.Contains("12 notifications while pop-ups were quiet", shown.TextContent);
        Assert.Contains("Mail 5 · Chat 4 · iDesk 3", shown.TextContent);
        Assert.Contains("Summary", shown.TextContent);
        Assert.Empty(cut.FindAll(".nb-timer"));

        await cut.InvokeAsync(() => shown.Click());
        Assert.Equal("http://localhost/notifications", ctx.Services.GetRequiredService<NavigationManager>().Uri);
        cut.WaitForAssertion(() => Assert.Empty(notifs.ActiveBanners));
    }
}
