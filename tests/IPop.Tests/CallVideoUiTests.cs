using System.Net;
using System.Reflection;
using Bunit;
using IPop.Application.Calls;
using IPop.Application.Chat;
using IPop.Web.Components.Calls;
using IPop.Web.Components.Phone.Chat;
using IPop.Web.Components.Phone.Directory;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// 1:1 video UI (mockup call-video-share 01-05, 10): the call window, the video stage, the Camera control, the gear to
/// Meeting settings and the "Video call" buttons next to Call. With video off (server switch Calls:Video:Enabled=false, the
/// localStorage opt-out '0', or no call config yet) none of it
/// exists and the call window is exactly the voice call it was.
[Collection("AvatarPhotos")]
public class CallVideoUiTests
{
    private static readonly AudioPanel Panel = new([new AudioDevice("", "Default - Mic")], [new AudioDevice("", "Default - Speakers")]);
    private static readonly VideoState Capable = new(true, true, false, false, false, false, "user");

    // ---------- flag off: nothing changes ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Flag_off_the_1to1_window_is_the_voice_call_it_was(bool phone)
    {
        using var ctx = Context(phone, out var calls);
        SetCurrent(calls, ActiveCall());
        var cut = Rendered(ctx, calls);

        var window = cut.Find(".callx-window");
        foreach (var c in new[] { "vx-win", "vx-on", "vx-vid" }) Assert.DoesNotContain(c, window.ClassList);
        Assert.StartsWith("Voice call with", window.GetAttribute("aria-label"));
        Assert.Empty(cut.FindAll(".vx-cam"));
        Assert.Empty(cut.FindAll(".vx-stage, .vx-layer"));
        Assert.NotNull(cut.Find(".callx-body .callx-meters"));
        Assert.Equal(["Mute", "Audio", "End"], cut.FindAll(".callx-controls > button").Select(b => b.TextContent.Trim()).Where(l => l != "Add person"));
        cut.Find(".callx-audio").Click();
        Assert.Empty(cut.FindAll(".vx-gear"));
    }

    [Fact]
    public void Flag_off_no_Video_call_buttons_anywhere()
    {
        using var ctx = Context(true, out var calls);
        Assert.False(calls.VideoFeature);
        var now = ctx.Render<CallNowPanel>(p => p.Add(x => x.OnCall, () => { }));
        Assert.Empty(now.FindAll(".vx-videobtn"));
        Assert.Contains("press Call.", now.Markup);

        var info = ctx.Render<ChatInfoPhone>(p => p.Add(x => x.Room, Dm()).Add(x => x.Title, "Jane"));
        Assert.Equal(["Call", "Meeting", "Search", "Mute"], info.FindAll(".m-chat-acts4 > *").Select(b => b.TextContent.Trim()));
        Assert.Equal("video", info.Find(".m-chat-acts4 a i").GetAttribute("data-lucide"));
        Assert.DoesNotContain("vx-acts5", info.Find(".m-chat-acts4").ClassName);

        var person = ctx.Render<PersonPhone>(p => p.Add(x => x.Person, Person()));
        Assert.DoesNotContain("Video", person.Find(".m-directory-actions").TextContent);
    }

    // ---------- flag on ----------

    [Fact]
    public void Flag_on_desktop_window_is_440_with_a_Camera_control_that_waits_for_the_connection()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { CanVideo = false });
        var cut = Rendered(ctx, calls);

        Assert.Contains("vx-win", cut.Find(".callx-window").ClassList);
        var cam = cut.Find(".vx-cam");
        Assert.True(cam.HasAttribute("disabled"));
        Assert.Equal("Camera off", cam.GetAttribute("aria-label"));
        Assert.Equal(["Mute", "Camera", "Share", "Audio", "End"], cut.FindAll(".callx-controls > button").Select(b => b.TextContent.Trim()).Where(l => l != "Add person"));

        calls.OnConnectionStateChanged("connected");   // connected, but the other side's iPop has no video
        cut.WaitForAssertion(() => Assert.Equal("Camera unavailable: this person needs to update iPop", cut.Find(".vx-cam").GetAttribute("aria-label")));
        Assert.Equal("This person needs to update iPop", cut.Find(".vx-cam").GetAttribute("title"));
    }

    [Fact]
    public void My_camera_on_shows_the_stage_my_mirrored_self_view_and_their_big_avatar()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { CameraOn = true });
        var cut = Rendered(ctx, calls);

        Assert.Contains("vx-live", cut.Find(".vx-cam").ClassList);
        Assert.Equal("true", cut.Find(".vx-cam").GetAttribute("aria-pressed"));
        Assert.NotNull(cut.Find(".vx-stage .vx-self video.mirror[data-call-video=local-camera][muted]"));
        Assert.Contains("nocam", cut.Find(".vx-remote").ClassList);
        Assert.Contains("camera is off", cut.Find(".vx-off").TextContent);
        Assert.True(cut.Find("video[data-call-video=remote-camera]").HasAttribute("hidden"));
        Assert.Empty(cut.FindAll(".callx-body"));
        Assert.Empty(cut.FindAll(".vx-flip"));   // one camera: nothing to flip to
        Assert.StartsWith("Video call with", cut.Find(".callx-window").GetAttribute("aria-label"));
    }

    [Fact]
    public void Their_camera_on_phone_full_bleed_header_says_Video_call_and_a_toast_says_so_once()
    {
        using var ctx = Context(true, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable);
        var cut = Rendered(ctx, calls);
        var toasts = ctx.Services.GetRequiredService<ToastService>();

        calls.OnVideoState(Capable with { PeerCameraOn = true, Cameras = 2, CameraOn = true });
        cut.WaitForAssertion(() => Assert.Contains("vx-vid", cut.Find(".callx-window").ClassList));
        var window = cut.Find(".callx-window");
        Assert.Contains("vx-on", window.ClassList);
        Assert.NotNull(cut.Find(".vx-layer .vx-bg video[data-call-video=remote-camera]:not([hidden])"));
        Assert.Contains("Video call ·", cut.Find(".m-call-tt small").TextContent);
        Assert.NotNull(cut.Find(".m-call-tt .vx-ind"));
        Assert.NotNull(cut.Find(".vx-self.ph .vx-flip[aria-label='Flip camera']"));
        Assert.Contains(toasts.Active, t => t.Message.EndsWith("turned on the camera"));

        calls.OnVideoState(Capable with { PeerCameraOn = true, Cameras = 2, CameraOn = true });   // same state again: no second toast
        Assert.Single(toasts.Active, t => t.Message.EndsWith("turned on the camera"));
    }

    [Fact]
    public void Gear_in_the_1to1_Audio_panel_opens_Meeting_settings_with_the_camera_list()
    {
        using var ctx = Context(false, out var calls);
        ctx.JSInterop.Setup<List<CameraChoice>>("ipopCallVideoDevices.list").SetResult([new("c1", "Integrated Webcam", "", true), new("c2", "Logitech C920", "", false)]);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { CameraOn = true });
        var cut = Rendered(ctx, calls);

        cut.Find(".callx-audio").Click();
        cut.Find(".vx-pop-h .vx-gear").Click();
        cut.WaitForAssertion(() => Assert.Contains("Meeting settings", cut.Find(".callx-audio-pop .mx-set-h").TextContent));
        Assert.Equal(["Integrated Webcam", "Logitech C920"], cut.FindAll("[aria-label=Camera] .cap-opt").Select(b => b.TextContent.Trim()));
        Assert.Empty(cut.FindAll(".mx-tabs"));   // Devices only: the Sound tab acts on a meeting's own microphone

        ctx.JSInterop.Setup<VideoResult>("ipopCallVideo.selectCamera", "c2").SetResult(new VideoResult(true));
        cut.FindAll("[aria-label=Camera] .cap-opt")[1].Click();
        Assert.Single(ctx.JSInterop.Invocations["ipopCallVideo.selectCamera"]);
    }

    [Fact]
    public void Video_call_buttons_show_when_the_flag_is_on()
    {
        using var ctx = Context(true, out var calls);
        VideoOn(calls);
        var fired = new List<string>();

        var now = ctx.Render<CallNowPanel>(p => p.Add(x => x.OnCall, () => fired.Add("call")).Add(x => x.OnVideoCall, () => fired.Add("video"))
            .Add(x => x.VideoFirst, true).Add(x => x.Peer, new MemberSearchRow("u1", "Jane", null, null, Guid.NewGuid())));
        Assert.Contains("press Call or Video call", now.Markup);
        var video = now.Find(".vx-videobtn");
        Assert.Contains("vx-armed", video.ClassList);
        video.Click();
        Assert.Equal(["video"], fired);

        var info = ctx.Render<ChatInfoPhone>(p => p.Add(x => x.Room, Dm()).Add(x => x.Title, "Jane").Add(x => x.OnVideoCall, () => fired.Add("info")));
        Assert.Equal(["Call", "Video", "Meeting", "Search", "Mute"], info.FindAll(".m-chat-acts4 > *").Select(b => b.TextContent.Trim()));
        Assert.Contains("vx-acts5", info.Find(".m-chat-acts4").ClassName);
        Assert.Equal("calendar-plus", info.Find(".m-chat-acts4 a i").GetAttribute("data-lucide"));
        info.FindAll(".m-chat-acts4 > button")[1].Click();

        var person = ctx.Render<PersonPhone>(p => p.Add(x => x.Person, Person()).Add(x => x.OnVideoCall, () => fired.Add("person")));
        person.FindAll(".m-directory-actions > button").Single(b => b.TextContent.Trim() == "Video").Click();
        Assert.Equal(["video", "info", "person"], fired);
    }

    // ---------- CallState: "Video call" turns the camera on once connected ----------

    [Fact]
    public async Task Video_call_turns_the_camera_on_once_both_sides_can_do_video()
    {
        using var ctx = Context(false, out var calls);
        ctx.JSInterop.Setup<VideoResult>("ipopCallVideo.setCamera", true).SetResult(new VideoResult(true));
        VideoOn(calls);
        var room = ActiveCall();
        SetCurrent(calls, room);
        typeof(CallState).GetField("_startCameraFor", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(calls, room.Id);

        calls.OnVideoState(Capable with { CanVideo = false });
        Assert.Empty(ctx.JSInterop.Invocations["ipopCallVideo.setCamera"]);
        calls.OnVideoState(Capable);
        await Task.Yield();
        Assert.Equal(true, Assert.Single(ctx.JSInterop.Invocations["ipopCallVideo.setCamera"]).Arguments[0]);
        calls.OnVideoState(Capable with { CameraOn = false, PeerCameraOn = true });   // later states never start it again
        Assert.Single(ctx.JSInterop.Invocations["ipopCallVideo.setCamera"]);
    }

    [Fact]
    public async Task Video_call_with_the_flag_off_is_a_plain_call()
    {
        using var ctx = Context(false, out var calls);
        await calls.CreateVideoAsync("u1");   // the POST 404s here: no room, nothing armed
        Assert.Null(typeof(CallState).GetField("_startCameraFor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(calls));
    }

    // ---------- helpers ----------

    internal static void VideoOn(CallState calls, string share = "yes") =>
        typeof(CallState).GetProperty(nameof(CallState.Support))!.SetValue(calls, new CallSupport(true, true, true, true, Video: true, Share: share));

    private static ChatRoomDto Dm() => new(Guid.NewGuid(), "dm", null, null, 2, 1,
        [new MemberDto(Guid.NewGuid(), "1", "Me", "member", "on"), new MemberDto(Guid.NewGuid(), "2", "Jane Kurniawan", "member", "on")], "member", []);

    private static Employee Person() => new Employee("Jane Kurniawan", "", "", "", "Office", "ICT", "ict", "Sepanjang", "sja", "",
        "jane@example.invalid", "on", "#123528") with { UserId = Guid.NewGuid() };

    internal static IRenderedComponent<GlobalCallOverlay> Rendered(BunitContext ctx, CallState calls)
    {
        var cut = ctx.Render<GlobalCallOverlay>();
        calls.OnDevicesChanged();
        cut.WaitForState(() => cut.FindAll(".callx-audio").Count == 1);
        return cut;
    }

    internal static CallRoomDto ActiveCall() => new(
        Guid.NewGuid(), CallKind.User, CallStatus.Active, null, Guid.NewGuid(),
        DateTime.UtcNow, DateTime.UtcNow, null, null,
        [
            new CallParticipantDto(Guid.NewGuid(), "100", "Jane Kurniawan", CallParticipantStatus.Accepted, false, false, null),
            new CallParticipantDto(Guid.NewGuid(), "200", "Budi Santoso", CallParticipantStatus.Accepted, false, false, null),
        ]);

    internal static void SetCurrent(CallState calls, CallRoomDto room) =>
        typeof(CallState).GetProperty(nameof(CallState.Current))!.SetValue(calls, room);

    internal static BunitContext Context(bool phone, out CallState calls, HttpMessageHandler? handler = null)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.Setup<AudioPanel>("ipopCallDevices.describe").SetResult(Panel);
        var http = new HttpClient(handler ?? new NotFound()) { BaseAddress = new Uri("http://localhost/") };
        var js = ctx.JSInterop.JSRuntime;
        var auth = new AuthState(http, js);
        calls = new CallState(auth, http, js);
        var phoneState = new PhoneState(js);
        phoneState.OnPhoneChanged(phone);
        var toasts = new ToastService();
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(calls);
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(phoneState);
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(new ConfirmService());
        ctx.Services.AddSingleton(new MeetingRoomState(auth, js, calls, toasts));
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddScoped<OverlayStack>();
        return ctx;
    }

    private sealed class NotFound : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
