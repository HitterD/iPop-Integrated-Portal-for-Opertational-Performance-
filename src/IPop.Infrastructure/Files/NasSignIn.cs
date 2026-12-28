namespace IPop.Infrastructure.Files;

/// <summary>
/// A sign-in that was sent to the NAS and those waiting for it. It goes on when they leave; a session the NAS then opens
/// for nobody is handed to <paramref name="nobodyLeft"/>. The one who sent it is the first to wait.
/// </summary>
public sealed class NasSignIn(Task<string> sid, Action<string> nobodyLeft)
{
    private readonly Lock _gate = new();
    private int _waiting = 1;
    private bool _abandoned;

    public Task<string> Sid => sid;

    /// <summary>False when the NAS has answered already.</summary>
    public bool TryJoin()
    {
        lock (_gate)
        {
            if (_abandoned || sid.IsCompleted) return false;
            _waiting++;
            return true;
        }
    }

    public async Task<string> WaitAsync(CancellationToken ct)
    {
        try { return await sid.WaitAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (_gate) _waiting--;
            _ = sid.ContinueWith(t => Abandon(t.Result), CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private void Abandon(string session)
    {
        lock (_gate)
        {
            if (_waiting > 0 || _abandoned) return;
            _abandoned = true;
        }
        nobodyLeft(session);
    }
}
