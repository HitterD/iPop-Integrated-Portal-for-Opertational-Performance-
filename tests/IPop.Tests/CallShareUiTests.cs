using System.Net;
using Bunit;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static IPop.Tests.CallVideoUiTests;

namespace IPop.Tests;

/// Screen share in 1:1 calls (mockup call-video-share 06-09): the Share control per platform, the sender banner, the
/// viewer stage (760 px desktop window, phone pinch area), "one screen at a time" and the server's IsScreenSharing flag.
/// Off with the video flag like the rest of 1:1 video.
[Collection("AvatarPhotos")]
public class CallShareUiTests
{
    private static readonly VideoState Capable = new(true, true, false, false, false, false, "user");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Flag_off_no_Share_control_and_no_banner(bool phone)
    {
        using var ctx = Context(phone, out var calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { Enabled = false, Sharing = true, PeerSharing = true });
        var cut = Rendered(ctx, calls);
        Assert.Empty(cut.FindAll(".vx-share, .vx-banner, .vx-stage, .vx-layer"));
        Assert.DoesNotContain("vx-recv", cut.Find(".callx-window").ClassList);
    }

    [Fact]
    public void Desktop_Share_starts_the_browser_picker_and_Stop_share_plus_banner_end_it()
    {
        using var ctx = Context(false, out var calls);
        ctx.JSInterop.Setup<VideoResult>("ipopCallShare.start").SetResult(new VideoResult(true));
        ctx.JSInterop.Setup<VideoResult>("ipopCallShare.stop").SetResult(new VideoResult(true));
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable);
        var cut = Rendered(ctx, calls);

        var share = cut.Find(".vx-share");
        Assert.Null(share.GetAttribute("aria-disabled"));
        Assert.Equal("Share", share.TextContent.Trim());
        share.Click();
        Assert.Single(ctx.JSInterop.Invocations["ipopCallShare.start"]);

        calls.OnVideoState(Capable with { Sharing = true });
        cut.WaitForAssertion(() => Assert.Equal("Stop share", cut.Find(".vx-share").TextContent.Trim()));
        Assert.Contains("vx-live", cut.Find(".vx-share").ClassList);
        var banner = cut.Find(".vx-banner");
        Assert.Contains("You are sharing your screen", banner.TextContent);
        Assert.Contains("can see everything on it", banner.TextContent);
        Assert.NotNull(cut.Find(".callx-window.vx-full.vx-ban"));   // PR 4: sharing = the full screen, green frame + banner
        Assert.Contains("Stop sharing", cut.Find(".vx-banner .vx-stop").TextContent);
        cut.Find(".vx-banner .vx-stop").Click();
        Assert.Single(ctx.JSInterop.Invocations["ipopCallShare.stop"]);
    }

    [Fact]
    public void Share_waits_for_the_connection_and_never_opens_the_picker_early()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { CanVideo = false });
        var cut = Rendered(ctx, calls);
        Assert.Equal("true", cut.Find(".vx-share").GetAttribute("aria-disabled"));
        cut.Find(".vx-share").Click();
        Assert.Empty(ctx.JSInterop.Invocations["ipopCallShare.start"]);
    }

    [Theory]
    [InlineData("no", "This device can't share its screen")]
    [InlineData("native", "Share your screen from a computer")]
    public void Phone_Share_stays_visible_faded_and_explains_why(string support, string title)
    {
        using var ctx = Context(true, out var calls);
        VideoOn(calls, support);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable);
        var cut = Rendered(ctx, calls);

        var share = cut.Find(".vx-share");
        Assert.Equal("true", share.GetAttribute("aria-disabled"));   // focusable, not disabled: the explanation can be read
        Assert.False(share.HasAttribute("disabled"));
        share.Click();
        cut.WaitForAssertion(() => Assert.Contains(title, cut.Find(".vx-share-sheet .vx-na-card").TextContent));
        Assert.Contains("still see a screen someone shares", cut.Find(".vx-na-card").TextContent);
        Assert.Empty(ctx.JSInterop.Invocations["ipopCallShare.start"]);
    }

    [Fact]
    public void Their_screen_desktop_is_the_full_screen_with_the_cameras_as_one_movable_group()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { PeerSharing = true, CameraOn = true });
        var cut = Rendered(ctx, calls);

        var screen = cut.Find(".callx-window.vx-full");   // PR 4: the share is a stage of the full screen (no 760 px window)
        Assert.StartsWith("Screen share with", screen.GetAttribute("aria-label"));
        Assert.Contains("is sharing their screen", cut.Find(".vx-top .vx-sub").TextContent);
        Assert.NotNull(cut.Find(".vx-stage.is-share.is-full video.vx-shot[data-call-video=remote-screen][muted]"));
        var group = cut.Find(".vx-thumbs");
        Assert.Equal("movable", group.GetAttribute("aria-roledescription"));
        Assert.Equal(2, group.QuerySelectorAll(".vx-th").Length);   // their avatar (camera off) + my camera
        Assert.Contains("off", group.QuerySelectorAll(".vx-th")[0].ClassList);
        Assert.NotNull(group.QuerySelector(".vx-th video[data-call-video=local-camera]"));
        Assert.Empty(cut.FindAll(".vx-tag, .vx-fs"));   // the name/timer and Full screen live in the top bar
        var attach = ctx.JSInterop.Invocations["ipopCallCorners.attach"].Last();
        Assert.Contains("shareCorner", System.Text.Json.JsonSerializer.Serialize(attach.Arguments[1]));
    }

    [Fact]
    public void Their_screen_phone_pinch_area_header_says_Screen_share()
    {
        using var ctx = Context(true, out var calls);
        VideoOn(calls, "no");
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { PeerSharing = true, PeerCameraOn = true });
        var cut = Rendered(ctx, calls);

        Assert.NotNull(cut.Find(".vx-share-layer .vx-pan[data-share-pan] video[data-call-video=remote-screen]"));
        Assert.Contains("Screen share ·", cut.Find(".m-call-tt small").TextContent);
        Assert.Equal("monitor-up", cut.Find(".m-call-tt .vx-ind i").GetAttribute("data-lucide"));
        Assert.NotNull(cut.Find(".vx-th video[data-call-video=remote-camera]"));
        Assert.Equal("Pinch to zoom", cut.Find("[data-share-zoom]").TextContent);
        Assert.NotEmpty(ctx.JSInterop.Invocations["ipopCallShare.zoom"]);
    }

    [Fact]
    public void Replaced_share_says_who_started_and_that_mine_stopped()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable);
        _ = Rendered(ctx, calls);
        var toasts = ctx.Services.GetRequiredService<ToastService>();

        calls.OnShareReplaced();
        var t = Assert.Single(toasts.Active, t => t.Title?.EndsWith("started sharing") == true);
        Assert.Equal("Your screen share stopped. Only one screen can be shared at a time.", t.Message);
        Assert.Equal("monitor-off", t.Icon);
    }

    [Fact]
    public async Task My_share_turning_on_and_off_is_recorded_on_the_server()
    {
        var api = new Recorder();
        using var ctx = Context(false, out var calls, api);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable);
        calls.OnVideoState(Capable with { Sharing = true });
        calls.OnVideoState(Capable with { Sharing = false });
        await Task.Delay(50);
        Assert.Equal(["true", "false"], api.Screen);
    }

    private sealed class Recorder : HttpMessageHandler
    {
        public List<string> Screen { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/api/calls/signal" && request.Content is not null)
            {
                var body = System.Text.Json.JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct)).RootElement;
                Assert.Equal("update", body.GetProperty("action").GetString());
                Screen.Add(body.GetProperty("isScreenSharing").GetRawText());
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
