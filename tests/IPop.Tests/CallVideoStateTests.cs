using System.Reflection;
using Bunit;
using IPop.Application.Calls;
using IPop.Web.Services;
using Microsoft.JSInterop;
using Xunit;

namespace IPop.Tests;

/// Camera for 1:1 calls (CallState.Video.cs): the JS media state is mirrored, the "media" hub signal carries two
/// booleans only, group/meeting calls never show video, and Add person on a video call stops it with a notice.
public class CallVideoStateTests
{
    private static readonly Guid CallId = Guid.NewGuid();

    private static CallRoomDto Room(string kind = CallKind.User, string status = CallStatus.Active) =>
        new(CallId, kind, status, null, Guid.NewGuid(), DateTime.UtcNow, DateTime.UtcNow, null, null, [],
            null, null, null, null);

    private static readonly VideoState Capable = new(true, true, false, false, false, false, "user");

    [Fact]
    public void Nothing_is_on_without_a_call()
    {
        using var ctx = Context(out var calls);
        calls.OnVideoState(Capable with { CameraOn = true, PeerCameraOn = true });
        Assert.False(calls.CanVideo);
        Assert.False(calls.CameraOn);
        Assert.False(calls.PeerCameraOn);
    }

    [Fact]
    public void Active_1to1_call_mirrors_the_js_state()
    {
        using var ctx = Context(out var calls);
        SetCurrent(calls, Room());
        calls.OnVideoState(Capable with { CameraOn = true, PeerCameraOn = true, Facing = "environment" });
        Assert.True(calls.CanVideo);
        Assert.True(calls.CameraOn);
        Assert.True(calls.PeerCameraOn);
        Assert.Equal("environment", calls.CameraFacing);
        Assert.False(calls.Sharing);
    }

    [Theory]
    [InlineData(CallKind.Group)]
    [InlineData(CallKind.AdHoc)]
    public void Group_and_adhoc_calls_have_no_video(string kind)
    {
        using var ctx = Context(out var calls);
        SetCurrent(calls, Room(kind));
        calls.OnVideoState(Capable with { CameraOn = true, PeerCameraOn = true });
        Assert.False(calls.CanVideo);
        Assert.False(calls.CameraOn);
        Assert.False(calls.PeerCameraOn);
    }

    [Fact]
    public void Ringing_call_has_no_video_yet()
    {
        using var ctx = Context(out var calls);
        SetCurrent(calls, Room(status: CallStatus.Ringing));
        calls.OnVideoState(Capable);
        Assert.False(calls.CanVideo);
    }

    [Fact]
    public async Task Video_flag_off_by_default_means_no_video_at_all()
    {
        using var ctx = Context(out var calls);
        SetCurrent(calls, Room());
        calls.OnConnectionStateChanged("connected");
        calls.OnVideoState(Capable with { Enabled = false, CameraOn = true, PeerCameraOn = true });
        Assert.False(calls.VideoEnabled);
        Assert.False(calls.CanVideo);
        Assert.False(calls.CameraOn);
        Assert.False(calls.PeerCameraOn);
        Assert.False(calls.PeerNeedsUpdate);   // hidden, not "needs update"
        Assert.False(await calls.ToggleCameraAsync());
        Assert.Empty(ctx.JSInterop.Invocations["ipopCallVideo.setCamera"]);

        var sent = new List<WebRtcSignalDto>();
        calls.SignalSink = s => { sent.Add(s); return Task.CompletedTask; };
        await calls.OnVideoSignal(CallId, "{\"cam\":false,\"screen\":false}");
        Assert.Empty(sent);   // no "media" signal while off
    }

    [Fact]
    public void Old_peer_connected_without_video_reads_as_needs_update()
    {
        using var ctx = Context(out var calls);
        SetCurrent(calls, Room());
        calls.OnConnectionStateChanged("connected");
        calls.OnVideoState(Capable with { CanVideo = false });
        Assert.True(calls.PeerNeedsUpdate);
        Assert.False(calls.CanVideo);

        calls.OnVideoState(Capable);
        Assert.False(calls.PeerNeedsUpdate);
    }

    [Fact]
    public async Task Toggle_camera_asks_js_and_reports_a_denied_camera()
    {
        using var ctx = Context(out var calls);
        SetCurrent(calls, Room());
        calls.OnVideoState(Capable);
        ctx.JSInterop.Setup<VideoResult>("ipopCallVideo.setCamera", _ => true)
            .SetResult(new VideoResult(false, "denied", "Camera permission was denied. Allow the camera for this site, then try again."));

        Assert.False(await calls.ToggleCameraAsync());
        Assert.Equal(true, Assert.Single(ctx.JSInterop.Invocations["ipopCallVideo.setCamera"]).Arguments[0]);
        Assert.StartsWith("Camera permission was denied", calls.LastError);
    }

    [Fact]
    public async Task Toggle_camera_does_nothing_when_the_peer_cannot_do_video()
    {
        using var ctx = Context(out var calls);
        SetCurrent(calls, Room());
        calls.OnVideoState(Capable with { CanVideo = false });
        Assert.False(await calls.ToggleCameraAsync());
        Assert.Empty(ctx.JSInterop.Invocations["ipopCallVideo.setCamera"]);
    }

    [Fact]
    public async Task Turning_the_camera_off_always_reaches_js()
    {
        using var ctx = Context(out var calls);
        SetCurrent(calls, Room());
        calls.OnVideoState(Capable with { CameraOn = true });
        ctx.JSInterop.Setup<VideoResult>("ipopCallVideo.setCamera", _ => true).SetResult(new VideoResult(true));
        Assert.True(await calls.ToggleCameraAsync());
        Assert.Equal(false, Assert.Single(ctx.JSInterop.Invocations["ipopCallVideo.setCamera"]).Arguments[0]);
    }

    [Fact]
    public async Task Media_signal_goes_out_as_type_media_with_the_payload_only()
    {
        using var ctx = Context(out var calls);
        SetCurrent(calls, Room());
        calls.OnVideoState(Capable);
        var sent = new List<WebRtcSignalDto>();
        calls.SignalSink = s => { sent.Add(s); return Task.CompletedTask; };

        await calls.OnVideoSignal(CallId, "{\"cam\":true,\"screen\":false}");
        await calls.OnVideoSignal(Guid.NewGuid(), "{\"cam\":true}");   // not this call: dropped

        var one = Assert.Single(sent);
        Assert.Equal("media", one.Type);
        Assert.Equal(CallId, one.CallId);
        Assert.Equal("{\"cam\":true,\"screen\":false}", one.Payload);
        Assert.Null(one.From);
    }

    [Fact]
    public async Task Peer_media_signal_is_handed_to_js_and_junk_is_dropped()
    {
        using var ctx = Context(out var calls);
        await Private(calls, "OnPeerMediaAsync", new WebRtcSignalDto(CallId, "media", "{\"cam\":true}"));
        await Private(calls, "OnPeerMediaAsync", new WebRtcSignalDto(CallId, "media", new string('x', 500)));
        await Private(calls, "OnPeerMediaAsync", new WebRtcSignalDto(CallId, "media", ""));
        var call = Assert.Single(ctx.JSInterop.Invocations["ipopCallVideo.peerMedia"]);
        Assert.Equal(CallId, call.Arguments[0]);
        Assert.Equal("{\"cam\":true}", call.Arguments[1]);
    }

    [Fact]
    public async Task Add_person_on_a_video_call_stops_video_and_says_why()
    {
        using var ctx = Context(out var calls);
        SetCurrent(calls, Room());
        calls.OnVideoState(Capable with { CameraOn = true });
        ctx.JSInterop.Setup<bool>("ipopCallVideo.stopAll", _ => true).SetResult(true);
        ctx.JSInterop.Setup<bool>("ipopGroupCall.join", _ => true).SetResult(true);

        await Private(calls, "UpgradeToLiveKitAsync", Room(CallKind.AdHoc) with { LiveKitUrl = "wss://lk", LiveKitToken = "tok" });

        Assert.Single(ctx.JSInterop.Invocations["ipopCallVideo.stopAll"]);
        var order = ctx.JSInterop.Invocations.Select(i => i.Identifier).ToList();
        Assert.True(order.IndexOf("ipopCallVideo.stopAll") < order.IndexOf("ipopGroupCall.join"), "camera closes before the group join");
        Assert.Equal("Video stopped: calls with more than two people are audio only.", calls.VideoNotice);
        Assert.False(calls.CameraOn);

        SetCurrent(calls, null);
        Assert.Null(calls.VideoNotice);   // tied to that call
    }

    [Fact]
    public async Task Add_person_on_an_audio_only_call_has_no_notice()
    {
        using var ctx = Context(out var calls);
        SetCurrent(calls, Room());
        ctx.JSInterop.Setup<bool>("ipopCallVideo.stopAll", _ => true).SetResult(false);
        ctx.JSInterop.Setup<bool>("ipopGroupCall.join", _ => true).SetResult(true);
        await Private(calls, "UpgradeToLiveKitAsync", Room(CallKind.AdHoc) with { LiveKitUrl = "wss://lk", LiveKitToken = "tok" });
        Assert.Null(calls.VideoNotice);
    }

    private static void SetCurrent(CallState calls, CallRoomDto? room) =>
        typeof(CallState).GetProperty(nameof(CallState.Current))!.SetValue(calls, room);

    private static async Task Private(CallState calls, string method, params object[] args)
    {
        var m = typeof(CallState).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(nameof(CallState), method);
        await (Task)m.Invoke(calls, args)!;
    }

    private static BunitContext Context(out CallState calls)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(new NotFound()) { BaseAddress = new Uri("http://localhost/") };
        var js = ctx.JSInterop.JSRuntime;
        calls = new CallState(new AuthState(http, js), http, js);
        return ctx;
    }

    /// Heartbeat and GET keep the (ad-hoc) call live; anything else is 404.
    private sealed class NotFound : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/calls/{CallId}/heartbeat" || (request.Method == HttpMethod.Get && path == $"/api/calls/{CallId}"))
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(Room(CallKind.AdHoc), System.Text.Json.JsonSerializerOptions.Web),
                        System.Text.Encoding.UTF8, "application/json"),
                });
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }
}
