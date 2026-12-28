namespace IPop.Infrastructure.Files;

/// <summary>
/// Sign-ins under way. The brake only learns of a refusal when the NAS answers, so with a slow NAS a rush used to be
/// sent in full before the first refusal was back. Each sign-in therefore takes a place until it ends, and stored
/// ones wait, first come first served, while refusals + places have reached <see cref="NasBrakeOptions.CeilingFor"/>.
/// </summary>
public sealed partial class NasLoginBrake
{
    /// <summary>
    /// Longest wait for a place. Longer than the 20 s sign-in limit, so on a NAS that hangs the sign-ins under way
    /// end first and the waiting ones hear that it is down; together with that limit still under a minute.
    /// </summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);

    private readonly Dictionary<string, int> _underWay = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LinkedList<TaskCompletionSource>> _waiting = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One sign-in under way; disposing it (once or more) gives the place back.</summary>
    public sealed class Place(NasLoginBrake brake, string key, bool waited) : IDisposable
    {
        private int _left;
        public bool Waited { get; } = waited;
        public void Dispose() { if (Interlocked.Exchange(ref _left, 1) == 0) brake.Leave(key); }
    }

    /// <summary>Takes a place without waiting, also above the ceiling.</summary>
    public Place TakePlace(string key)
    {
        lock (_gate) return Take(key, waited: false);
    }

    /// <summary>
    /// Waits for a place; null when there was none within <see cref="MaxWait"/>. While the NAS is held nobody waits:
    /// the caller checks the hold and answers from it.
    /// </summary>
    public async Task<Place?> WaitForPlaceAsync(string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LinkedList<TaskCompletionSource>? queue;
        lock (_gate)
        {
            if (!_waiting.TryGetValue(key, out queue)) _waiting[key] = queue = [];
            if (queue.Count == 0 && HasRoom(key)) return Take(key, waited: false);
            queue.AddLast(turn);
        }
        try { await turn.Task.WaitAsync(MaxWait, _time, ct); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // Not in the queue any more = the place was given in the same moment: it is ours to give back.
            lock (_gate)
                if (!queue.Remove(turn)) Leave(key);
            if (ex is TimeoutException) return null;
            throw;
        }
        return new Place(this, key, waited: true);   // counted by Leave when it gave the turn
    }

    private Place Take(string key, bool waited)
    {
        _underWay[key] = _underWay.GetValueOrDefault(key) + 1;
        return new Place(this, key, waited);
    }

    private bool HasRoom(string key) =>
        IsHeld(key, out _, out _) || _underWay.GetValueOrDefault(key) + RecentFailures(key) < Options.CeilingFor(ServerOf(key));

    private void Leave(string key)
    {
        lock (_gate)
        {
            _underWay[key]--;
            if (!_waiting.TryGetValue(key, out var queue)) return;
            while (queue.First is { } next && HasRoom(key))
            {
                queue.RemoveFirst();
                _underWay[key]++;
                next.Value.SetResult();
            }
        }
    }

    /// <summary>Sign-ins the NAS has not answered yet (for tests and status).</summary>
    public int UnderWay(string key)
    {
        lock (_gate) return _underWay.GetValueOrDefault(key);
    }
}
