using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Infrastructure.Calls;
using IPop.Infrastructure.Hall;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.MeetingRooms;

/// Puts someone who was taken off a running room meeting out at once, and again every time they come back with the token
/// they still hold (security audit S3). LiveKit cannot revoke a token (v1.13 ignores RemoveParticipant's revoke_token_ts)
/// and hands out a fresh one on every connection, so refusing the join in iPop is not enough. The 30 s
/// <see cref="MeetingRoomBookingWorker"/> stays for everything else.
public sealed class MeetingRemovalGuard(IServiceProvider services, ILogger<MeetingRemovalGuard> log) : BackgroundService
{
    /// How often the table is read; also the pace while there is nobody to watch.
    public static readonly TimeSpan Calm = TimeSpan.FromSeconds(1);
    /// While someone could still come back: they are out before LiveKit renews their token, so the last one runs out.
    public static readonly TimeSpan Watching = TimeSpan.FromMilliseconds(250);
    /// Right after a removal or a comeback: sound reaches a new connection about 0.2 s after LiveKit lists it (measured).
    public static readonly TimeSpan Alert = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan AlertFor = TimeSpan.FromMinutes(1);
    /// Their last token has run out this long after they were last inside (LiveKit's own refreshed tokens live 10 minutes
    /// too), with room for clock differences.
    public static readonly TimeSpan Watch = MeetingRoomKeys.TokenTtl + TimeSpan.FromMinutes(2);

    internal sealed record Row(Guid MeetingId, Guid UserId, DateTime RemovedAt, string? Location);

    /// What the guard remembers between passes. After a restart everyone removed from a running meeting is watched anew.
    public sealed class Memory(DateTime startedUtc)
    {
        internal DateTime StartedAt { get; } = startedUtc;
        internal DateTime ReadAt { get; set; } = DateTime.MinValue;
        internal IReadOnlyList<Row> Rows { get; set; } = [];
        internal Dictionary<(Guid Meeting, Guid User), DateTime> LastInside { get; } = [];
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var memory = new Memory(DateTime.UtcNow);
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = Calm;
            try { wait = await TickAsync(services, memory, DateTime.UtcNow, stoppingToken, log); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogWarning(e, "Meeting removal guard pass failed"); wait = TimeSpan.FromSeconds(5); }
            try { await Task.Delay(wait, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// One pass; returns how long to wait before the next.
    public static async Task<TimeSpan> TickAsync(IServiceProvider sp, Memory memory, DateTime nowUtc, CancellationToken ct, ILogger? logger = null)
    {
        using var scope = sp.CreateScope();
        var liveKit = scope.ServiceProvider.GetRequiredService<ILiveKitRoomAdmin>();
        var media = scope.ServiceProvider.GetRequiredService<MeetingRoomMedia>();
        if (!media.BookingWorkerEnabled || !liveKit.IsConfigured) return TimeSpan.FromSeconds(30);
        var db = scope.ServiceProvider.GetRequiredService<IPopDbContext>();
        if (nowUtc - memory.ReadAt >= Calm)
        {
            var (ended, opened) = (nowUtc - RoomAccess.MaxOverrun, nowUtc + RoomAccess.Early);
            var read = await db.MeetingRemovedAttendees.AsNoTracking()
                .Join(db.Meetings.Where(m => m.EndAt > ended && m.StartAt <= opened), x => x.MeetingId, m => m.Id,
                    (x, m) => new Row(x.MeetingId, x.UserId, x.RemovedAt, m.Location)).ToListAsync(ct);
            (memory.Rows, memory.ReadAt) = (read, nowUtc);
            var known = read.Select(r => (r.MeetingId, r.UserId)).ToHashSet();
            foreach (var gone in memory.LastInside.Keys.Where(k => !known.Contains(k)).ToList()) memory.LastInside.Remove(gone);
        }
        // Since when they can hold no newer token.
        DateTime Since(Row r) => memory.LastInside.TryGetValue((r.MeetingId, r.UserId), out var inside) && inside > r.RemovedAt ? inside : r.RemovedAt;
        var watched = memory.Rows
            .Where(r => HallBooking.RoomKey(r.Location) is not null && nowUtc < (Since(r) > memory.StartedAt ? Since(r) : memory.StartedAt) + Watch).ToList();
        if (watched.Count == 0) return Calm;

        // Rooms side by side: one that does not answer must not hold up another.
        var rooms = await Task.WhenAll(watched.GroupBy(r => media.Room(HallBooking.RoomKey(r.Location)!, r.MeetingId)).Select(async g =>
        {
            try
            {
                var inside = (await liveKit.ListAsync(g.Key, ct)).Select(p => p.Identity).ToHashSet();
                return (Room: g.Key, Back: g.Where(r => inside.Contains(r.UserId.ToString())).ToList());
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { return (Room: g.Key, Back: []); }
        }));
        foreach (var (room, back) in rooms)
            foreach (var r in back)
            {
                // Invited again since the table was read: they may stay.
                if (!await MeetingRemovals.IsRemovedAsync(db, r.MeetingId, r.UserId, ct)) continue;
                memory.LastInside[(r.MeetingId, r.UserId)] = nowUtc;
                try { await liveKit.RemoveAsync(room, r.UserId.ToString(), ct); }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { continue; /* next pass */ }
                logger?.LogInformation("Meeting {Meeting}: removed attendee {User} put out of the room", r.MeetingId, r.UserId);
            }
        return watched.Any(r => nowUtc - Since(r) < AlertFor) ? Alert : Watching;
    }
}
