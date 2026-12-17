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

    /// Legacy only: presenceChanged(nik, status). Prefer the overload with the user id. Goes to the legacy group
    /// (every connection that has not called PresenceIdOnly, plus every admin), not to all (item 230 step C).
    public Task BroadcastAsync(string nik, string status, CancellationToken ct = default) =>
        realtime.ToGroupAsync(RealtimeEvents.PresenceLegacyGroup, RealtimeEvents.PresenceChanged, new RealtimeArgs(nik, status), ct);

    /// Item 230 step B: presenceChangedById(userId, status) carries no NIK; the legacy presenceChanged(nik, status)
    /// still goes out next to it for consumers that key presence by NIK (ChatState, Directory, Dashboard,
    /// EmployeeProfile, NewChatPanel, MainLayout). Additive: a client without a handler ignores the new event.
    /// Step C drops the legacy send once those consumers read the id event.
    public async Task BroadcastAsync(string nik, Guid? userId, string status, CancellationToken ct = default)
    {
        if (userId is { } id)
            await realtime.ToAllAsync(RealtimeEvents.PresenceChangedById, new RealtimeArgs(id, status), ct);
        await BroadcastAsync(nik, status, ct);
    }
}
