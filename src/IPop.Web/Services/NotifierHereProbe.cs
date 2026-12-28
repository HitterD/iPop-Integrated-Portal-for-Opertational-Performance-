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
    private bool showsSummary;
    /// The first answer (or failure) of this sign-in has arrived: until then <see cref="IsHere"/> is only a guess.
    public bool Settled => firstAnswer.Task.IsCompleted;
    private TaskCompletionSource firstAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset checkedAt = DateTimeOffset.MinValue;
    private readonly Lock gate = new();
    private Task? asking;
    /// Goes up with every <see cref="Reset"/>: an answer for the account before it is not written any more.
    private int session;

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

    /// Does the Notifier on this PC show the 08:00/13:00 summary itself? Asks again when the answer is older than
    /// <see cref="MaxAge"/>. No answer within <paramref name="max"/> = no: twice is better than not at all.
    public async Task<bool> ShowsSummaryAsync(TimeSpan max)
    {
        if (clock.GetUtcNow() - checkedAt > MaxAge)
        {
            var asked = RefreshAsync();   // also one that is already on its way
            if (await Task.WhenAny(asked, Task.Delay(max, clock)) != asked) return false;
        }
        return showsSummary;
    }

    /// Called when a notification arrives: re-reads in the background when the answer is older than <see cref="MaxAge"/>.
    public void RefreshIfStale()
    {
        if (clock.GetUtcNow() - checkedAt > MaxAge) _ = RefreshAsync();
    }

    /// Asks the server; while a question is on its way, callers wait for that one.
    public Task RefreshAsync()
    {
        lock (gate) return asking is { IsCompleted: false } ? asking : asking = AskAsync(session, firstAnswer);
    }

    private async Task AskAsync(int mine, TaskCompletionSource answered)
    {
        NotifierMeDto? me = null;
        try
        {
            // Not GetAsync: without a connection that repeats its last good answer, which may be hours old.
            var res = await auth.GetResultAsync<NotifierMeDto>("/api/notifier/me");
            if (res.Status == GetStatus.Ok) me = res.Value;
        }
        catch { }
        lock (gate)
            if (mine == session)
            {
                IsHere = me?.ThisPcOnline == true;
                showsSummary = me?.ThisPcShowsSummary == true;
                if (me is not null) checkedAt = clock.GetUtcNow();   // no answer: ask again next time
            }
        answered.TrySetResult();
    }

    public void Reset()
    {
        lock (gate)
        {
            session++;
            IsHere = showsSummary = false;
            checkedAt = DateTimeOffset.MinValue;
            if (asking is not null) firstAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);   // the old question still answers its own
            asking = null;
        }
    }

    private sealed record NotifierMeDto(bool ThisPcOnline = false, bool ThisPcShowsSummary = false);
}
