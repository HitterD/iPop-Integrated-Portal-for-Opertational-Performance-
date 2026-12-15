namespace IPop.Web.Services;

/// Is the iPop Notifier (Windows tray app) running on the PC this browser is on? Then it already plays the
/// notification sound, so iPop's own banner stays silent (BIGIS 71). The answer comes from /api/notifier/me
/// ("thisPcOnline": same address as the app's heartbeat, Windows browser) and is re-read at most every
/// <see cref="MaxAge"/> while notifications arrive. Unknown or failed = not here, so the sound plays.
public sealed class NotifierHereProbe(AuthState auth, TimeProvider? time = null)
{
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);

    public bool IsHere { get; private set; }
    /// The first answer (or failure) of this sign-in has arrived: until then <see cref="IsHere"/> is only a guess.
    public bool Settled => firstAnswer.Task.IsCompleted;
    private TaskCompletionSource firstAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset checkedAt = DateTimeOffset.MinValue;
    private int running;

    /// Waits for the first answer, at most <paramref name="max"/> (the first sound after a page load must not play
    /// while the Notifier — which plays it too — has not been asked yet).
    public async Task<bool> IsHereAfterFirstAnswerAsync(TimeSpan max)
    {
        if (!Settled)
        {
            RefreshIfStale();
            await Task.WhenAny(firstAnswer.Task, Task.Delay(max, clock));
        }
        return IsHere;
    }

    /// Called when a notification arrives: re-reads in the background when the answer is older than <see cref="MaxAge"/>.
    public void RefreshIfStale()
    {
        if (clock.GetUtcNow() - checkedAt > MaxAge) _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        if (Interlocked.Exchange(ref running, 1) == 1) return;
        try
        {
            var me = await auth.GetAsync<NotifierMeDto>("/api/notifier/me");
            IsHere = me?.ThisPcOnline == true;
            checkedAt = clock.GetUtcNow();
        }
        catch { IsHere = false; }
        finally { Interlocked.Exchange(ref running, 0); firstAnswer.TrySetResult(); }
    }

    public void Reset()
    {
        IsHere = false;
        checkedAt = DateTimeOffset.MinValue;
        if (firstAnswer.Task.IsCompleted) firstAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record NotifierMeDto(bool ThisPcOnline = false);
}
