using IPop.Application.Calls;
using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// Two offers that cross on a 1:1 call (both sides came back from a reload at about the same time, or two ICE restarts).
/// Before this, both sides rolled their own offer back and answered the other one; each then dropped the other's answer
/// (no offer pending any more), so neither had the other's real ICE credentials and the call sat on "Connecting audio…"
/// until the 20 s timeout. Same rule as the crossing "rejoin": the tab with the lower id keeps its offer, the other one
/// (the "polite" side) rolls back and answers.
public partial class CallState
{
    private static string? StripTab(string? from) => from is { } f && f.StartsWith("tab:", StringComparison.Ordinal) ? f[4..] : from;

    /// true = roll my offer back and answer theirs; false = keep mine, ignore theirs; null = unknown (no tab id, the
    /// same id): roll back, as an iPop before this change always did, so a mixed pair behaves exactly as before.
    internal static bool? PoliteTo(string? myTab, string? from)
    {
        if (string.IsNullOrEmpty(myTab) || StripTab(from) is not { Length: > 0 } peer) return null;
        var order = string.CompareOrdinal(myTab, peer);
        return order == 0 ? null : order > 0;
    }

    /// The peer reloaded or reconnected: whatever tab it is now is the peer, and our old peer connection is dead.
    /// Rebuild ours and answer its next offer. Both sides came back at once (both reloaded, an API restart): both sent
    /// "rejoin" and both offered. The tab with the lower id keeps its offer and sends it again (the peer may have been
    /// loading and missed it); a new connection here would take the peer's answer to the first offer and never connect.
    private async Task OnPeerRejoinAsync(WebRtcSignalDto signal)
    {
        _peerConnection = signal.From;
        WebRtcState = "reconnecting";
        StateChanged?.Invoke();
        if (_rejoinSentFor == signal.CallId && string.CompareOrdinal(_tabId, StripTab(signal.From)) < 0)
        {
            _rejoinSentFor = null;
            if (!await _js.InvokeAsync<bool>("ipopAudio.resendOffer", signal.CallId))
            {
                await _js.InvokeVoidAsync("ipopAudio.endCall", true);   // no offer of ours out (any more): a fresh one
                await _js.InvokeVoidAsync("ipopAudio.initCall", signal.CallId, true, _selfRef, _iceServers);
            }
        }
        else
        {
            _rejoinSentFor = null;
            await _js.InvokeVoidAsync("ipopAudio.resetPeer", signal.CallId);
        }
        if (ActiveMe?.IsMuted == true) await _js.InvokeVoidAsync("ipopAudio.setMute", true);
    }
}
