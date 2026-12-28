using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// <summary>
/// Screen share in 1:1 calls (js/webrtc-share.js, mockup call-video-share 06-09). Off with the video flag like the rest of
/// 1:1 video. Only one screen at a time: when the other side starts sharing while I share, mine stops (webrtc-video.js) and
/// <see cref="OnShareReplaced"/> says so. The server's participant flag IsScreenSharing follows my share for the call
/// history; what is on screen comes from the "media" signal (two booleans).
/// </summary>
public partial class CallState
{
    /// "yes" = this browser can share; "native" = the Android app (its WebView cannot capture the screen: share from a computer);
    /// "no" = a phone browser or an older engine.
    public string ShareSupport => Support?.Share is "yes" or "native" ? Support.Share : "no";

    /// The Share control can start a share now: connected, both sides can do video, and this device can capture the screen.
    public bool CanShare => CanVideo && ShareSupport == "yes";

    /// Start or stop sharing my screen. False = nothing changed (closed the picker, no video on this call, an error in
    /// <see cref="LastError"/>).
    public async Task<bool> ToggleShareAsync()
    {
        if (!VideoEnabled) return false;
        var stop = Sharing;
        if (!stop && !CanShare) return false;
        VideoResult? res;
        // Both sides pressing Share at the same moment: the smaller user id keeps sharing (deterministic on both sides).
        var winsTies = ActiveMe is { } me && RemotePeer is { } peer && me.UserId.CompareTo(peer.UserId) < 0;
        try { res = stop ? await _js.InvokeAsync<VideoResult>("ipopCallShare.stop") : await _js.InvokeAsync<VideoResult>("ipopCallShare.start", winsTies); }
        catch (JSException) { return false; }
        if (res is { Ok: false, Message.Length: > 0 }) LastError = res.Message;
        else if (res is { Ok: true }) LastError = null;
        StateChanged?.Invoke();
        return res?.Ok == true;
    }

    /// js: the other side started sharing while I shared; mine stopped (the one who starts last is shown).
    [JSInvokable]
    public void OnShareReplaced()
    {
        VideoToast?.Invoke($"{FirstNameOf(RemotePeer?.Name ?? "They")} started sharing", "Your screen share stopped. Only one screen can be shared at a time.", "monitor-off");
        StateChanged?.Invoke();
    }

    /// The participant flag on the server (call history, admin views). Best effort: the screen itself never waits on it.
    private async Task RecordSharingAsync(bool sharing)
    {
        if (Current is not { } room) return;
        // Not SignalAsync: a failed flag must never put an error on the call screen; the hub echo brings the room back.
        try { using var _ = await _auth.SendAsync(HttpMethod.Post, "/api/calls/signal", new { callId = room.Id, action = "update", isScreenSharing = sharing }); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException) { }
    }
}
