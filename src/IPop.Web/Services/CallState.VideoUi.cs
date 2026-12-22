using IPop.Application.Calls;
using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// <summary>
/// The screen side of 1:1 video (mockup call-video-share, pairs 01-05): the "Video call" buttons, the camera that turns on
/// by itself once a video call connects, the "Rina turned on the camera" toast, Flip, and the camera list of Meeting
/// settings. On by default; everything here is off while video is off (<see cref="VideoFeature"/>: server switch, opt-out, old
/// Android app): no button, no toast.
/// </summary>
public partial class CallState
{
    /// 1:1 video is on in this browser: the server allows it (Calls:Video:Enabled), no opt-out, and (Android app) 2.2.0+.
    /// Read with the browser checks when the call config is (re)loaded. The "Video call" buttons next to "Call" show only then.
    public bool VideoFeature => Support?.Video == true;

    /// A refresh before a call (EnsureFreshConfigAsync, a config is already stored) must not hold up ringing / answering
    /// for a slow API: the last values do for this call.
    internal static readonly TimeSpan ConfigFetchTimeout = TimeSpan.FromSeconds(3);
    /// The FIRST config (nothing stored: no ICE servers from the API, no TURN) is worth waiting for on a cold or busy API.
    internal static readonly TimeSpan FirstConfigFetchTimeout = TimeSpan.FromSeconds(15);

    /// /api/calls/config, with its video switch handed to webrtc-video.js first (so checkSupport sees it). No config (failed,
    /// or slower than the timeout) = everything keeps its last value: ICE servers, and the switch (off until the first config
    /// ever arrives); the next call tries again.
    private async Task<CallConfigDto?> FetchCallConfigAsync()
    {
        CallConfigDto? cfg = null;
        using var timeout = new CancellationTokenSource(_iceServers is null ? FirstConfigFetchTimeout : ConfigFetchTimeout);
        try { cfg = await _auth.GetAsync<CallConfigDto>("/api/calls/config", timeout.Token); }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or OperationCanceledException) { }
        if (cfg is not null)
        {
            try { await _js.InvokeVoidAsync("ipopCallVideo.configure", cfg.VideoEnabled); } catch (JSException) { }
        }
        return cfg;
    }

    /// The camera controls and the wider window belong on screen: a live 1:1 call with video switched on.
    public bool ShowVideoUi => IsVideoCall && (_video.Enabled || VideoFeature);

    /// Something to show on the video stage: my camera, the other person's, or their screen.
    public bool HasVideo => CameraOn || PeerCameraOn || PeerSharing;

    /// Cameras on this device (known once the camera permission was given).
    public int CameraCount => ShowVideoUi ? _video.Cameras : 0;

    /// On mobile data (or Data Saver): video is sent at a lower quality and a small "Low data" chip says so (no switch).
    public bool LowData => ShowVideoUi && _video.LowData;

    /// The link is poor: my camera video is paused so the voice keeps going ("Video paused").
    public bool VideoPaused => ShowVideoUi && _video.VideoPaused;

    /// The other side's camera is paused for THEIR poor link (their "media" signal says so): their picture is frozen.
    public bool PeerVideoPaused => CanVideo && _video.PeerVideoPaused;

    /// Flip is offered only when there is another camera to flip to.
    public bool CanFlip => CameraOn && _video.Cameras > 1;

    /// "Rina turned on the camera": shown by the call window as a neutral toast (it asks nothing of you).
    /// Arguments: title, optional detail line, Lucide icon.
    public event Action<string, string?, string>? VideoToast;

    // A "Video call" I placed: the camera turns on once the call connects and both sides can do video.
    private Guid? _startCameraFor;

    /// "Video call": an ordinary 1:1 call whose camera turns on by itself once connected. The ring on the other side is
    /// the same "Incoming call"; their camera stays off until they turn it on.
    public async Task<CallRoomDto?> CreateVideoAsync(string peerKey)
    {
        var room = await CreateAsync(peerKey);
        if (room is not null && VideoFeature)
        {
            _startCameraFor = room.Id;
            await StartPendingCameraAsync();   // the other side answered before the request returned
        }
        return room;
    }

    private void AfterVideoState(VideoState was)
    {
        if (_video.PeerCameraOn && !was.PeerCameraOn && CanVideo)
            VideoToast?.Invoke($"{FirstNameOf(RemotePeer?.Name ?? "They")} turned on the camera", null, "video");
        if (_video.Sharing != was.Sharing && IsVideoCall) _ = RecordSharingAsync(_video.Sharing);
        // Any state while a "Video call" waits (not only the moment video became possible): the call may not have been
        // marked active yet at that moment, and the capability round can finish before or after it.
        if (_startCameraFor is not null && _video.CanVideo) _ = StartPendingCameraAsync();
    }

    private async Task StartPendingCameraAsync()
    {
        if (_startCameraFor is not { } id) return;
        if (Current?.Id != id || IsGroup) { _startCameraFor = null; return; }
        if (!CanVideo) return;   // not connected yet (or the other side's iPop has no video: the button says so)
        _startCameraFor = null;
        if (!CameraOn) await ToggleCameraAsync();
    }

    /// Meeting settings -> Camera in a 1:1 call: the cameras of this device, the one in use ticked.
    public async Task<IReadOnlyList<CameraChoice>> ListCallCamerasAsync()
    {
        try { return await _js.InvokeAsync<List<CameraChoice>>("ipopCallVideoDevices.list"); }
        catch (Exception e) when (e is JSException or JSDisconnectedException or InvalidOperationException or TaskCanceledException) { return []; }
    }

    /// Use this camera now (camera on) or next time it turns on.
    public async Task<bool> SelectCallCameraAsync(string id)
    {
        try { return (await _js.InvokeAsync<VideoResult>("ipopCallVideo.selectCamera", id))?.Ok == true; }
        catch (Exception e) when (e is JSException or JSDisconnectedException or InvalidOperationException or TaskCanceledException) { return false; }
    }

    public async Task PreviewCallCameraAsync(string elementId)
    {
        try { await _js.InvokeVoidAsync("ipopCallVideoDevices.preview", elementId); }
        catch (Exception e) when (e is JSException or JSDisconnectedException or InvalidOperationException or TaskCanceledException) { }
    }
}
