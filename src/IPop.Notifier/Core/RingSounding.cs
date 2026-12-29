namespace IPop.Notifier.Core;

/// Tells the server that this PC is really sounding a meeting ring, so the person's web tab on the same PC can stay quiet
/// (double-ring contract part 1). "true" only while the player is Playing, repeated every 2 s; one "false" when it stops.
/// 404 = older server, not my ring or a ring that is over: nothing more is sent, the sound goes on. Pure, no Windows parts
/// (compiled into IPop.Tests). Calls come from one thread; the sends run one after another, so a "true" never lands
/// after the "false".
/// <param name="send">(sounding, reason) → the HTTP status.</param>
public sealed class RingSounding(Func<bool, string?, Task<int>> send)
{
    public const string Dismissed = "dismissed", Failed = "failed", Over = "ended";
    private const long RepeatMs = 2000;

    private Task chain = Task.CompletedTask;
    private long? lastSent;
    private bool told;       // the server was told "sounding" and not yet "stopped"
    private bool stopped;
    private volatile bool refused;

    /// Call often (the card does every 250 ms). <paramref name="failed"/>: Windows gave up on the sound.
    public void Beat(bool playing, bool failed, long nowMs)
    {
        if (stopped || refused) return;
        if (failed) { Silent(Failed); return; }
        if (!playing || (told && lastSent is { } at && nowMs - at < RepeatMs)) return;
        // A slow server: don't pile requests up, the next beat tries again.
        if (!chain.IsCompleted) return;
        told = true;
        lastSent = nowMs;
        Queue(true, null);
    }

    /// The card stopped ringing. Returns when everything queued was sent.
    public Task Stop(string reason)
    {
        if (!stopped) Silent(reason);
        stopped = true;
        return chain;
    }

    private void Silent(string reason)
    {
        if (!told || refused) return;
        told = false;
        Queue(false, reason);
    }

    private void Queue(bool sounding, string? reason) => chain = Send(chain, sounding, reason);

    private async Task Send(Task before, bool sounding, string? reason)
    {
        await before.ConfigureAwait(false);
        if (refused) return;
        // Anything else (5xx, offline): the next beat says it again.
        try { if (await send(sounding, reason).ConfigureAwait(false) is 404 or 405) refused = true; }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or InvalidOperationException) { }
    }
}
