using IPop.Application.Calls;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// <summary>
/// Camera for 1:1 calls (js/webrtc-video.js, on the call's own peer connection: no renegotiation). The media
/// state lives in JS and is mirrored here through <see cref="OnVideoState"/>; what the other side has on comes
/// over the hub as a "media" signal carrying two booleans (<c>{"cam":true,"screen":false}</c>), never a name or id.
/// Group, ad-hoc and meeting calls have no video here: every property reads false for them.
/// </summary>
public partial class CallState
{
    private VideoState _video = VideoState.None;

    /// Video is switched on for this browser's current 1:1 call (webrtc-video.js flag, off by default until every
    /// client filters video tracks off its audio element). Off = no camera UI at all, not a disabled one.
    public bool VideoEnabled => IsVideoCall && _video.Enabled;

    /// Both sides can do video: a 1:1 call, connected, and the other person runs an iPop that has it.
    public bool CanVideo => VideoEnabled && _video.CanVideo;

    /// Connected 1:1 call, but the other side's iPop has no video yet ("This person needs to update iPop").
    public bool PeerNeedsUpdate => VideoEnabled && WebRtcState == "connected" && !_video.CanVideo;

    public bool CameraOn => VideoEnabled && _video.CameraOn;

    /// Screen share comes with the next step; always false for now.
    public bool Sharing => VideoEnabled && _video.Sharing;

    public bool PeerCameraOn => CanVideo && _video.PeerCameraOn;

    public bool PeerSharing => CanVideo && _video.PeerSharing;

    /// "user" (front) or "environment" (back) on a phone; meaningless on a PC.
    public string CameraFacing => _video.Facing ?? "user";

    /// Set when Add person moved a call with video on to group audio; the screen says why the video stopped.
    /// Tied to that call: it reads null once the call is over.
    public string? VideoNotice => _videoNotice is { } n && Current?.Id == n.CallId ? n.Text : null;
    private (Guid CallId, string Text)? _videoNotice;

    private bool IsVideoCall => Current is not null && !IsGroup && !IsMeeting && IsActiveCall;

    /// Camera on/off. False = it did not change (no video on this call, permission denied, no camera);
    /// a reason the person can act on goes to <see cref="LastError"/>.
    public async Task<bool> ToggleCameraAsync()
    {
        if (!VideoEnabled) return false;
        var want = !CameraOn;
        if (want && !CanVideo) return false;
        VideoResult? res;
        try { res = await _js.InvokeAsync<VideoResult>("ipopCallVideo.setCamera", want); }
        catch (JSException) { return false; }
        if (res is { Ok: false, Message.Length: > 0 }) LastError = res.Message;
        else if (res is { Ok: true }) LastError = null;
        StateChanged?.Invoke();
        return res?.Ok == true;
    }

    /// Front/back camera on a phone, the next camera on a PC.
    public async Task<bool> FlipCameraAsync()
    {
        if (!CameraOn) return false;
        try { return (await _js.InvokeAsync<VideoResult>("ipopCallVideo.flipCamera"))?.Ok == true; }
        catch (JSException) { return false; }
    }

    /// js: the camera/peer state changed (also after the call's media closed: all false).
    [JSInvokable]
    public void OnVideoState(VideoState state)
    {
        var was = _video;
        _video = state ?? VideoState.None;
        AfterVideoState(was);
        StateChanged?.Invoke();
    }

    /// js: tell the other side what we have on. Relayed like the SDP, through the hub, stamped with our tab.
    [JSInvokable]
    public Task OnVideoSignal(Guid callId, string payload) =>
        Current?.Id == callId && !IsGroup && _video.Enabled ? SendSignalAsync(new WebRtcSignalDto(callId, "media", payload, Tab: _tabId)) : Task.CompletedTask;

    /// The peer's "media" signal (CallState.cs routes it here instead of to the SDP handler). Anything long is junk.
    private async Task OnPeerMediaAsync(WebRtcSignalDto signal)
    {
        if (signal.Payload is not { Length: > 0 and <= 200 } payload) return;
        try { await _js.InvokeVoidAsync("ipopCallVideo.peerMedia", signal.CallId, payload); }
        catch (JSException) { }
    }

    /// Add person on a call with the camera on: the call becomes group audio, so the camera closes and the
    /// screen says so. Called before the LiveKit join.
    private async Task StopVideoForGroupAsync(Guid callId)
    {
        try
        {
            if (await _js.InvokeAsync<bool>("ipopCallVideo.stopAll") || _video.PeerCameraOn || _video.PeerSharing)
                _videoNotice = (callId, "Video stopped: calls with more than two people are audio only.");
        }
        catch (JSException) { }
        _video = VideoState.None;
    }

    public void DismissVideoNotice()
    {
        _videoNotice = null;
        StateChanged?.Invoke();
    }

    /// Test seam: where outgoing signals go (the hub when unset).
    internal Func<WebRtcSignalDto, Task>? SignalSink { get; set; }

    private Task SendSignalAsync(WebRtcSignalDto signal)
    {
        if (SignalSink is { } sink) return sink(signal);
        return _hub?.State == HubConnectionState.Connected ? _hub.SendAsync("SendWebRtcSignal", signal) : Task.CompletedTask;
    }
}

/// Mirror of webrtc-video.js state(): what this side and the other side have on.
public record VideoState(bool Enabled, bool CanVideo, bool CameraOn, bool Sharing, bool PeerCameraOn, bool PeerSharing, string? Facing, int Cameras = 0, bool LowData = false, bool VideoPaused = false, bool PeerVideoPaused = false)
{
    public static readonly VideoState None = new(false, false, false, false, false, false, null);
}

public record VideoResult(bool Ok, string? Code = null, string? Message = null, string? Facing = null);
