using IPop.Application.Realtime;

namespace IPop.Api.Presence;

/// All presence sends go through here so endpoints/workers never touch hub types.
public class PresenceBroadcaster(IRealtime realtime)
{
    private readonly object gate = new();
    private readonly Dictionary<string, string> known = [];

    /// Tracks the last broadcast state. The sweep passes announceFirst=false so
    /// its initial snapshot is silent; request-driven changes announce immediately.
    public bool Track(string nik, string status, bool announceFirst = true)
    {
        lock (gate)
        {
            if (known.TryGetValue(nik, out var previous) && previous == status) return false;
            var first = !known.ContainsKey(nik);
            known[nik] = status;
            return !first || announceFirst;
        }
    }

    /// Before the first beat after an API restart: what everyone already reads from the stored row, so a person whose
    /// status did not change is not announced to every tab. Does nothing once the person is known (the first of two
    /// beats running side by side read the row before either of them wrote it).
    public void Seed(string nik, string status)
    {
        lock (gate) known.TryAdd(nik, status);
    }

    /// Legacy only: presenceChanged(nik, status). Prefer the overload with the user id. Goes to the legacy group only:
    /// admins, plus non-admins only while a rollback/transition switch is on (item 261, see PresenceLegacyPolicy).
    public Task BroadcastAsync(string nik, string status, CancellationToken ct = default) =>
        realtime.ToGroupAsync(RealtimeEvents.PresenceLegacyGroup, RealtimeEvents.PresenceChanged, new RealtimeArgs(nik, status), ct);

    /// presenceChangedById(userId, status) carries no NIK and goes to everyone; every Web consumer reads it. The
    /// legacy presenceChanged(nik, status) goes next to it to the legacy group (admins by default; item 261).
    public async Task BroadcastAsync(string nik, Guid? userId, string status, CancellationToken ct = default)
    {
        if (userId is { } id)
            await realtime.ToAllAsync(RealtimeEvents.PresenceChangedById, new RealtimeArgs(id, status), ct);
        await BroadcastAsync(nik, status, ct);
    }
}
