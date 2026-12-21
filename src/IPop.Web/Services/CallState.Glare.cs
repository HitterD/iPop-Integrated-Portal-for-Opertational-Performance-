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

    /// Set while my own rejoin builds its connection and offer. The peer's signals for that call wait meanwhile and are
    /// handled right after, in order: one that slipped in between (an offer of the peer that came back at the same moment)
    /// made me the answerer while my "rejoin" had already made the peer reset and wait for MY offer, which never came
    /// ("Reconnecting…" on one side, "Audio failed" on the other). Afterwards both tie-breaks see the state they expect.
    private Guid? _rejoining;
    private readonly List<WebRtcSignalDto> _heldSignals = new();
    private const int MaxHeldSignals = 500;   // ICE candidates of a few seconds; more is junk

    private Task OnWebRtcSignalAsync(WebRtcSignalDto signal)
    {
        if (_rejoining != signal.CallId) return HandleWebRtcSignalAsync(signal);
        if (_heldSignals.Count < MaxHeldSignals) _heldSignals.Add(signal);
        return Task.CompletedTask;
    }

    /// My rejoin is set up (or failed): the held signals in arrival order; newer ones keep queueing behind them until done.
    private async Task ReleaseHeldSignalsAsync()
    {
        try
        {
            while (_heldSignals.Count > 0)
            {
                var next = _heldSignals[0];
                _heldSignals.RemoveAt(0);
                try { await HandleWebRtcSignalAsync(next); }
                catch (JSException) { }
            }
        }
        finally
        {
            _heldSignals.Clear();
            _rejoining = null;
        }
    }

    private async Task HandleWebRtcSignalAsync(WebRtcSignalDto signal)
    {
        // Only the device that owns the call negotiates media; the account's other
        // tabs would otherwise answer the same offer and break the caller's session.
        if (Current is null || Current.Id != signal.CallId || _ownedCallId != signal.CallId) return;
        if (_peerCallId != signal.CallId) { _peerCallId = signal.CallId; _peerConnection = null; }
        _selfRef ??= DotNetObjectReference.Create(this);
        if (signal.Type == "rejoin") { await OnPeerRejoinAsync(signal); return; }
        if (signal.From is not null)
        {
            if (_peerConnection is null && signal.Type is "offer" or "answer") _peerConnection = signal.From;
            else if (_peerConnection is not null && _peerConnection != signal.From) return;
        }
        // The peer took our rejoin offer: a "rejoin" of theirs from now on is their own reload, not one crossing ours.
        if (signal.Type == "answer" && _rejoinSentFor == signal.CallId) _rejoinSentFor = null;
        await (signal.Type == "media" ? OnPeerMediaAsync(signal) : _js.InvokeVoidAsync("ipopAudio.handleSignal", signal.CallId, signal.Type, signal.Payload, PoliteTo(_tabId, signal.From)).AsTask());
    }
}
