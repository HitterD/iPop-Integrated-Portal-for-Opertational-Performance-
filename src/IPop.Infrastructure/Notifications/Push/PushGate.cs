namespace IPop.Infrastructure.Notifications.Push;

/// Leaves a push service alone while it is down or refuses us (5xx, 429, timeout, no internet): when several devices in a row fail,
/// its pushes wait untouched in the outbox and one at a time is tried until it answers again. One per API process; shared by the
/// worker loops. Calls are always tried: they are few and end in a minute.
public sealed class PushGate
{
    private const int DevicesToPause = 3;
    private static readonly TimeSpan FirstPause = TimeSpan.FromSeconds(5), LongestPause = TimeSpan.FromMinutes(1), LongestAsked = TimeSpan.FromMinutes(5);
    /// Longer than one send may take (the transports give up after 15 s).
    private static readonly TimeSpan TryOut = TimeSpan.FromSeconds(20);

    private sealed class Service { public readonly HashSet<Guid> Failed = []; public int Pauses; public DateTime Until; public bool Trying; }
    private readonly Dictionary<string, Service> services = [];

    public List<string> Paused(DateTime now)
    {
        lock (services) return [.. services.Where(s => s.Value.Until > now).Select(s => s.Key)];
    }

    /// May this be sent now? After a pause only the first asker may, until its answer is in.
    public bool TryEnter(string provider, DateTime now)
    {
        lock (services)
        {
            if (!services.TryGetValue(provider, out var s) || s.Pauses == 0) return true;
            if (s.Until > now) return false;
            (s.Until, s.Trying) = (now + TryOut, true);
            return true;
        }
    }

    public void Report(string provider, Guid subscription, PushSendOutcome outcome, DateTime now)
    {
        lock (services)
        {
            // Any real answer, a refusal of this one push too, means the service works.
            if (outcome.Result != PushSendResult.Transient) { services.Remove(provider); return; }
            if (!services.TryGetValue(provider, out var s)) services[provider] = s = new Service();
            s.Failed.Add(subscription);
            // Already paused: this one was under way when the pause began.
            if (s.Failed.Count < DevicesToPause || s.Until > now && !s.Trying) return;
            var pause = TimeSpan.FromSeconds(Math.Min(LongestPause.TotalSeconds, FirstPause.TotalSeconds * Math.Pow(2, Math.Min(s.Pauses, 10))));
            if (outcome.RetryAfter is { } asked && asked > pause) pause = asked < LongestAsked ? asked : LongestAsked;
            (s.Pauses, s.Until, s.Trying) = (s.Pauses + 1, now + pause, false);
        }
    }
}
