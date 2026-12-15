namespace IPop.Web.Services;

/// Is the iPop Notifier (Windows tray app) running on the PC this browser is on? Then it already plays the
/// notification sound, so iPop's own banner stays silent (BIGIS 71). The answer comes from /api/notifier/me
/// ("thisPcOnline": same address as the app's heartbeat, Windows browser) and is re-read at most every
/// <see cref="MaxAge"/> while notifications arrive. Unknown or failed = not here, so the sound plays.
public sealed class NotifierHereProbe(AuthState auth)
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);

    public bool IsHere { get; private set; }
    private DateTime checkedAt = DateTime.MinValue;
    private int running;

    /// Called when a notification arrives: re-reads in the background when the answer is older than <see cref="MaxAge"/>.
    public void RefreshIfStale()
    {
        if (DateTime.UtcNow - checkedAt > MaxAge) _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        if (Interlocked.Exchange(ref running, 1) == 1) return;
        try
        {
            var me = await auth.GetAsync<NotifierMeDto>("/api/notifier/me");
            IsHere = me?.ThisPcOnline == true;
            checkedAt = DateTime.UtcNow;
        }
        catch { IsHere = false; }
        finally { Interlocked.Exchange(ref running, 0); }
    }

    public void Reset()
    {
        IsHere = false;
        checkedAt = DateTime.MinValue;
    }

    private sealed record NotifierMeDto(bool ThisPcOnline = false);
}
