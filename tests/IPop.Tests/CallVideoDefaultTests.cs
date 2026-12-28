using System.Net;
using System.Reflection;
using System.Text;
using Bunit;
using IPop.Web.Components.Calls;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// 1:1 video is on by default with a server kill switch: /api/calls/config's videoEnabled reaches webrtc-video.js
/// (ipopCallVideo.configure) BEFORE ipopAudio.checkSupport reads the switch, so the "Video call" / Camera / Share controls
/// follow the server. The JS side of the switch (no config = off, server false = off, localStorage '0' = off) is in
/// tests/webrtc-video-native.test.cjs.
[Collection("AvatarPhotos")]
public class CallVideoDefaultTests
{
    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData(null, null)]   // an API from before the switch: the JS treats the missing field as "allowed"
    public async Task Config_hands_the_server_switch_to_the_video_script_before_the_browser_checks(string? json, bool? expected)
    {
        using var ctx = CallVideoUiTests.Context(false, out var calls, new Config(json));
        ctx.JSInterop.Setup<CallSupport>("ipopAudio.checkSupport").SetResult(new CallSupport(true, true, true, true, Video: expected != false, Share: "yes"));
        await LoadConfigAsync(calls);

        var names = ctx.JSInterop.Invocations.Select(i => i.Identifier).ToList();
        var configure = Assert.Single(ctx.JSInterop.Invocations["ipopCallVideo.configure"]);
        Assert.Equal(expected, (bool?)configure.Arguments[0]);
        Assert.True(names.IndexOf("ipopCallVideo.configure") < names.IndexOf("ipopAudio.checkSupport"), string.Join(", ", names));
        Assert.Equal(expected != false, calls.VideoFeature);
    }

    [Fact]
    public async Task No_config_leaves_the_video_script_untouched()
    {
        using var ctx = CallVideoUiTests.Context(false, out var calls);   // /api/calls/config 404s
        ctx.JSInterop.Setup<CallSupport>("ipopAudio.checkSupport").SetResult(new CallSupport(true, true, true, true));
        await LoadConfigAsync(calls);
        Assert.Empty(ctx.JSInterop.Invocations["ipopCallVideo.configure"]);
        Assert.False(calls.VideoFeature);
        Assert.NotNull(calls.Support);   // the browser checks still ran
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Video_call_Camera_and_Share_follow_the_server_switch(bool on)
    {
        using var ctx = CallVideoUiTests.Context(false, out var calls, new Config(on ? "true" : "false"));
        // What webrtc-video.js answers after configure(on) in a desktop browser.
        ctx.JSInterop.Setup<CallSupport>("ipopAudio.checkSupport").SetResult(new CallSupport(true, true, true, true, Video: on, Share: "yes"));
        await LoadConfigAsync(calls);

        // As Calls.razor / Chat / Directory / profile pass it: a "Video call" handler only when VideoFeature.
        var now = calls.VideoFeature
            ? ctx.Render<CallNowPanel>(p => p.Add(x => x.OnCall, () => { }).Add(x => x.OnVideoCall, () => { }))
            : ctx.Render<CallNowPanel>(p => p.Add(x => x.OnCall, () => { }));
        Assert.Equal(on ? 1 : 0, now.FindAll(".vx-videobtn").Count);

        CallVideoUiTests.SetCurrent(calls, CallVideoUiTests.ActiveCall());
        var cut = CallVideoUiTests.Rendered(ctx, calls);
        Assert.Equal(on ? 1 : 0, cut.FindAll(".vx-cam").Count);
        Assert.Equal(on ? 1 : 0, cut.FindAll(".vx-share").Count);
        var labels = cut.FindAll(".callx-controls > button").Select(b => b.TextContent.Trim()).Where(l => l != "Add person");
        Assert.Equal(on ? ["Mute", "Camera", "Share", "Audio", "End"] : ["Mute", "Audio", "End"], labels);
        if (!on) Assert.StartsWith("Voice call with", cut.Find(".callx-window").GetAttribute("aria-label"));   // the voice call it was
    }

    [Fact]
    public void Video_call_camera_starts_even_when_video_became_possible_before_the_call_was_marked_active()
    {
        using var ctx = CallVideoUiTests.Context(false, out var calls);
        CallVideoUiTests.VideoOn(calls);
        var active = CallVideoUiTests.ActiveCall();
        CallVideoUiTests.SetCurrent(calls, active with { Status = IPop.Application.Calls.CallStatus.Ringing });
        typeof(CallState).GetField("_startCameraFor", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(calls, active.Id);
        var capable = new VideoState(true, true, false, false, false, false, "user");

        calls.OnVideoState(capable);   // the capability round finished while this tab still shows the call ringing
        Assert.Empty(ctx.JSInterop.Invocations["ipopCallVideo.setCamera"]);

        CallVideoUiTests.SetCurrent(calls, active);
        calls.OnConnectionStateChanged("connected");   // no new capability transition: "connected" picks it up
        Assert.Equal(true, Assert.Single(ctx.JSInterop.Invocations["ipopCallVideo.setCamera"]).Arguments[0]);
        calls.OnVideoState(capable with { CameraOn = true });
        calls.OnConnectionStateChanged("connected");
        Assert.Single(ctx.JSInterop.Invocations["ipopCallVideo.setCamera"]);   // once per Video call
    }

    [Fact]
    public void Video_call_camera_starts_on_a_later_state_too()
    {
        using var ctx = CallVideoUiTests.Context(false, out var calls);
        CallVideoUiTests.VideoOn(calls);
        var active = CallVideoUiTests.ActiveCall();
        CallVideoUiTests.SetCurrent(calls, active with { Status = IPop.Application.Calls.CallStatus.Ringing });
        typeof(CallState).GetField("_startCameraFor", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(calls, active.Id);
        var capable = new VideoState(true, true, false, false, false, false, "user");
        calls.OnVideoState(capable);
        CallVideoUiTests.SetCurrent(calls, active);
        calls.OnVideoState(capable with { PeerCameraOn = false, Cameras = 1 });   // e.g. their first "media" signal
        Assert.Single(ctx.JSInterop.Invocations["ipopCallVideo.setCamera"]);
    }

    [Fact]
    public async Task A_slow_refresh_never_holds_up_the_call_the_last_values_stay()
    {
        var slow = new Slow(TimeSpan.FromSeconds(30));
        using var ctx = CallVideoUiTests.Context(false, out var calls, slow);
        ctx.JSInterop.Setup<CallSupport>("ipopAudio.checkSupport").SetResult(new CallSupport(true, true, true, true));
        StoredIceServers(calls);   // a config from earlier: this is the refresh before a call
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await LoadConfigAsync(calls);
        sw.Stop();

        Assert.True(sw.Elapsed < CallState.ConfigFetchTimeout + TimeSpan.FromSeconds(2), $"took {sw.Elapsed}");
        Assert.True(slow.Cancelled, "the request was cancelled at the short timeout, not left hanging");
        Assert.Empty(ctx.JSInterop.Invocations["ipopCallVideo.configure"]);   // the switch keeps its last value
        Assert.Empty(ctx.JSInterop.Invocations["ipopAudio.configure"]);       // and so do the ICE servers
        Assert.NotNull(calls.Support);                                         // the browser checks still ran
    }

    [Fact]
    public async Task The_first_config_waits_past_the_short_timeout_on_a_slow_API()
    {
        // Nothing stored yet (cold start / busy API): giving up at 3 s would leave the call without the API's STUN/TURN.
        var slow = new Slow(CallState.ConfigFetchTimeout + TimeSpan.FromSeconds(2), "true");
        using var ctx = CallVideoUiTests.Context(false, out var calls, slow);
        ctx.JSInterop.Setup<CallSupport>("ipopAudio.checkSupport").SetResult(new CallSupport(true, true, true, true, Video: true));
        await LoadConfigAsync(calls);

        Assert.False(slow.Cancelled, "not cancelled at the 3 s refresh timeout");
        Assert.True(CallState.FirstConfigFetchTimeout > slow.Delay);
        Assert.Equal(true, (bool?)Assert.Single(ctx.JSInterop.Invocations["ipopCallVideo.configure"]).Arguments[0]);
        Assert.Single(ctx.JSInterop.Invocations["ipopAudio.configure"]);     // the API's ICE servers reach the call
        Assert.True(calls.VideoFeature);
    }

    private static void StoredIceServers(CallState calls) =>
        typeof(CallState).GetField("_iceServers", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(calls, (System.Text.Json.JsonElement?)System.Text.Json.JsonDocument.Parse("[{\"urls\":\"stun:127.0.0.1:3478\"}]").RootElement.Clone());

    /// An API that answers after <paramref name="delay"/> (honours the request's cancellation); with a config or a 404.
    private sealed class Slow(TimeSpan delay, string? videoEnabled = null) : HttpMessageHandler
    {
        public TimeSpan Delay => delay;
        public bool Cancelled { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) { Cancelled = true; throw; }
            if (videoEnabled is null || request.RequestUri?.AbsolutePath != "/api/calls/config") return new HttpResponseMessage(HttpStatusCode.NotFound);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"iceServers\":[{{\"urls\":\"stun:127.0.0.1:3478\"}}],\"ringTimeoutSeconds\":45,\"videoEnabled\":{videoEnabled}}}", Encoding.UTF8, "application/json"),
            };
        }
    }

    private static Task LoadConfigAsync(CallState calls) =>
        (Task)typeof(CallState).GetMethod("LoadConfigAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(calls, null)!;

    /// /api/calls/config with or without videoEnabled; everything else 404s.
    private sealed class Config(string? videoEnabled) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.AbsolutePath != "/api/calls/config") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var field = videoEnabled is null ? "" : $",\"videoEnabled\":{videoEnabled}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"iceServers\":[{{\"urls\":\"stun:127.0.0.1:3478\"}}],\"ringTimeoutSeconds\":45{field}}}", Encoding.UTF8, "application/json"),
            });
        }
    }
}
