using Bunit;
using IPop.Web.Components.Calls;
using IPop.Web.Services;
using Xunit;
using static IPop.Tests.CallVideoUiTests;

namespace IPop.Tests;

/// Minimized 1:1 call with video (mockup call-video-share 10) and the adaptive-quality states (11): the floating window
/// on a computer, the pill thumbnail on a phone, the "Low data" chip and "Video paused". Voice-only calls and the flag off
/// keep the existing pill exactly.
[Collection("AvatarPhotos")]
public class CallFloatUiTests
{
    private static readonly VideoState Capable = new(true, true, false, false, false, false, "user");

    private static void Minimize(IRenderedComponent<GlobalCallOverlay> cut, bool phone) =>
        cut.Find(phone ? ".m-call-top .callx-icon" : ".callx-head .callx-icon, .vx-top .vx-min").Click();   // the full video screen minimizes from its top bar

    [Fact]
    public void Flag_off_minimized_call_is_the_pill_it_was()
    {
        using var ctx = Context(false, out var calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { Enabled = false, PeerCameraOn = true, LowData = true });
        var cut = Rendered(ctx, calls);
        Minimize(cut, false);
        Assert.NotNull(cut.Find(".callx-pill"));
        Assert.Empty(cut.FindAll(".mx-float, .vx-pthumb, .vx-avwrap, .vx-low"));
        Assert.DoesNotContain("video", cut.Find(".callx-pill-text small").TextContent);
    }

    [Fact]
    public void Voice_only_call_minimized_keeps_the_pill_with_the_flag_on()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable);
        var cut = Rendered(ctx, calls);
        Minimize(cut, false);
        Assert.NotNull(cut.Find(".callx-pill"));
        Assert.Empty(cut.FindAll(".mx-float"));
    }

    [Fact]
    public void Desktop_minimized_video_call_floats_with_their_camera_and_the_controls()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { PeerCameraOn = true });
        var cut = Rendered(ctx, calls);
        Minimize(cut, false);

        var win = cut.Find(".mx-float.vx-call-float");
        Assert.Empty(cut.FindAll(".callx-pill"));
        Assert.Contains("has-v", win.QuerySelector(".fv")!.ClassName);
        Assert.NotNull(win.QuerySelector(".fb.mxf-mic[aria-label=Mute]"));
        Assert.NotNull(win.QuerySelector(".fb.mxf-cam[aria-label='Start video']"));
        Assert.NotNull(win.QuerySelector(".fb.leave[aria-label='End call']"));
        Assert.NotEmpty(ctx.JSInterop.Invocations["ipopCallVideo.useFloat"]);
        Assert.NotEmpty(ctx.JSInterop.Invocations["ipopMeetingFloat.attach"]);
        Assert.Equal("camera", ctx.JSInterop.Invocations["ipopMeetingFloat.show"].Last().Arguments[1]);

        cut.Find(".mx-float .fx[aria-label='Back to call']").Click();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".callx-window")));
        Assert.Empty(cut.FindAll(".mx-float"));
    }

    [Fact]
    public void Desktop_float_shows_their_screen_first()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { PeerCameraOn = true, PeerSharing = true });
        var cut = Rendered(ctx, calls);
        Minimize(cut, false);
        Assert.Contains("is sharing", cut.Find(".mx-float .who").TextContent);
        Assert.Contains("scr", cut.Find(".mx-float .fv").ClassName);
        Assert.NotNull(cut.Find(".vx-fface video[data-call-video=remote-camera]"));
        Assert.Equal("screen", ctx.JSInterop.Invocations["ipopMeetingFloat.show"].Last().Arguments[1]);
    }

    [Theory]
    [InlineData(false, "remote-camera", " · video")]
    [InlineData(true, "remote-screen", " · sharing")]
    public void Phone_pill_gets_a_thumbnail_of_their_screen_or_camera(bool sharing, string key, string label)
    {
        using var ctx = Context(true, out var calls);
        VideoOn(calls, "no");
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { PeerCameraOn = true, PeerSharing = sharing });
        var cut = Rendered(ctx, calls);
        Minimize(cut, true);
        Assert.NotNull(cut.Find($".callx-pill .vx-pthumb video[data-call-video={key}][muted]"));
        Assert.Contains(label, cut.Find(".callx-pill-text small").TextContent);
        Assert.Empty(cut.FindAll(".mx-float"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Low_data_chip_shows_only_on_mobile_data(bool phone)
    {
        using var ctx = Context(phone, out var calls);
        VideoOn(calls, phone ? "no" : "yes");
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { PeerCameraOn = true });
        var cut = Rendered(ctx, calls);
        Assert.Empty(cut.FindAll(".vx-low"));
        calls.OnVideoState(Capable with { PeerCameraOn = true, LowData = true });
        cut.WaitForAssertion(() => Assert.Equal("Low data", cut.Find(".vx-low").TextContent.Trim()));
        Assert.Equal("status", cut.Find(".vx-low").GetAttribute("role"));
    }

    [Fact]
    public void Poor_link_pauses_video_and_says_the_voice_goes_on()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnConnectionStateChanged("connected");
        calls.OnQualityChanged("poor");
        calls.OnVideoState(Capable with { PeerCameraOn = true, VideoPaused = true });
        var cut = Rendered(ctx, calls);
        Assert.Contains("frozen", cut.Find(".vx-remote").ClassName);
        Assert.Contains("Video paused", cut.Find(".vx-pause").TextContent);
        Assert.Contains("Video is paused so you can still hear each other", cut.Find(".callx-weak").TextContent);
    }

    [Fact]
    public void Their_paused_camera_says_Video_paused_instead_of_a_frozen_picture()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { PeerCameraOn = true, PeerVideoPaused = true });
        var cut = Rendered(ctx, calls);
        Assert.Contains("frozen", cut.Find(".vx-remote").ClassName);
        Assert.Contains("connection is weak", cut.Find(".vx-pause").GetAttribute("title"));
        Assert.Empty(cut.FindAll(".callx-weak"));   // my own link is fine: no note about mine
    }
}
