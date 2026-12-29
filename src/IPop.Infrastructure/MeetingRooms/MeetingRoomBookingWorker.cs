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

/// Meeting rooms v2 §1.5: keeps every hall room inside its booking. Every 30 s (and right at a takeover moment), per room:
/// <list type="number">
/// <item>asks LiveKit who is inside (EG_ recorders ignored);</item>
/// <item>removes everyone RoomAccess does not let in now (no current booking, or "outsider" of the current one). This
/// one rule covers a token reused after the booking (tokens live 10 min), an attendee removed from / declining the
/// booking (Review Focus 1) and the next booking's lock window starting (Review Focus 2: only the people not allowed in
/// the new booking leave; RoomAccess makes the newer booking current exactly at StartAt − 10 min);</item>
/// <item>rewrites the room metadata (<see cref="RoomMetadata"/>): endAt / nextStartAt / takeoverAt and, one minute
/// before a takeover, who will be moved out.</item>
/// </list>
/// After EndAt with no next booking the room stays current while it stays occupied (at most 4 h); once it is seen empty
/// (<see cref="RoomOccupancyTracker"/>), RoomAccess has no current booking and nobody can rejoin, even with a valid token.
public sealed class MeetingRoomBookingWorker(IServiceProvider services, ILogger<MeetingRoomBookingWorker> log) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = Interval;
            try
            {
                var now = DateTime.UtcNow;
                var due = await TickAsync(services, now, stoppingToken, log);
                // Wake at the next warning/takeover moment when it comes before the normal tick.
                if (due is { } d && d - now < wait) wait = d - now < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : d - now;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogWarning(e, "Meeting room booking pass failed"); }
            try { await Task.Delay(wait, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    /// One pass over the five rooms. Returns the earliest upcoming moment that needs a pass of its own (a takeover's
    /// one-minute warning or the takeover itself), or null. A failure in one room (LiveKit, database, anything) is
    /// logged and the other rooms still get their pass.
    public static async Task<DateTime?> TickAsync(IServiceProvider sp, DateTime nowUtc, CancellationToken ct, ILogger? logger = null)
    {
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IPopDbContext>();
        var liveKit = scope.ServiceProvider.GetRequiredService<ILiveKitRoomAdmin>();
        var tracker = scope.ServiceProvider.GetRequiredService<RoomOccupancyTracker>();
        var media = scope.ServiceProvider.GetService<MeetingRoomMedia>() ?? new MeetingRoomMedia(scope.ServiceProvider.GetService<Microsoft.Extensions.Configuration.IConfiguration>());
        if (!media.BookingWorkerEnabled || !liveKit.IsConfigured) return null;
        var egress = scope.ServiceProvider.GetService<ILiveKitEgress>();
        List<string> mediaRooms;
        try { mediaRooms = (await liveKit.ListRoomsAsync(ct)).Where(x => media.Parse(x) is not null).ToList(); }
        catch
        {
            foreach (var (key, _) in HallBooking.Rooms) tracker.ObserveFailed(key);
            throw;
        }
        DateTime? due = null;
        // nowUtc is the tick's start; each room is dated by when its own LiveKit listing returned.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (var (key, _) in HallBooking.Rooms)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await RoomAsync(db, liveKit, tracker, media, egress, mediaRooms, key, () => nowUtc + clock.Elapsed, ct) is { } d && (due is null || d < due)) due = d;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger?.LogWarning(e, "Meeting room {Room}: booking pass failed", key);
                db.ChangeTracker.Clear();
                tracker.ObserveFailed(key);
            }
        }
        try { await CleanupRingsAsync(db, nowUtc, ct); }
        catch (Exception e) when (!ct.IsCancellationRequested) { logger?.LogWarning(e, "Meeting ring cleanup failed"); }
        return due;
    }

    private static async Task<DateTime?> RoomAsync(IPopDbContext db, ILiveKitRoomAdmin liveKit, RoomOccupancyTracker tracker,
        MeetingRoomMedia media, ILiveKitEgress? egress, IReadOnlyList<string> mediaRooms, string key,
        Func<DateTime> clock, CancellationToken ct)
    {
        var session = await BookingMediaSession.ObserveAsync(db, liveKit, tracker, media, key, clock(), ct);
        var nowUtc = clock();
        var occupancy = session.Booking is null ? RoomOccupancy.Empty : tracker.Observe(key, session.People.Count > 0, nowUtc);
        var (current, next) = await RoomAccess.BookingsAsync(db, key, nowUtc, occupancy, ct);
        var boundaryOk = await RecordingBoundary.EndPreviousAsync(db, egress, media, key, current?.MeetingId, nowUtc, ct);
        // Old tokens may reconnect only to their old session. Evict them there, never admit them into the successor.
        foreach (var stale in mediaRooms.Where(r => media.Parse(r) is { } p && p.Key == key && p.MeetingId != current?.MeetingId))
            foreach (var p in await liveKit.ListAsync(stale, ct))
                if (!p.Identity.StartsWith("EG_", StringComparison.Ordinal)) await liveKit.RemoveAsync(stale, p.Identity, ct);
        if (current is null) return NextDue(next, nowUtc);
        var lkRoom = media.Room(key, current.MeetingId);
        var inside = session.People.Select(p => p.Identity).ToList();
        if (inside.Count == 0) return NextDue(next, nowUtc);

        var stay = new List<string>();
        foreach (var identity in inside)
        {
            var allowed = boundaryOk && current is not null && Guid.TryParse(identity, out var uid)
                && RoomAccess.MayEnter(await RoomAccess.RoleAsync(db, current, uid, ct));
            if (allowed) { stay.Add(identity); continue; }
            try { await liveKit.RemoveAsync(lkRoom, identity, ct); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { stay.Add(identity); /* next pass */ }
        }
        if (stay.Count > 0)
        {
            var json = await RoomMetadata.ComposeAsync(db, key, nowUtc, stay, occupancy, ct);
            if (tracker.MetadataDue(key, json, nowUtc))
            {
                await liveKit.UpdateRoomMetadataAsync(lkRoom, json, ct);
                tracker.MetadataWritten(key, json, nowUtc);
            }
        }
        return NextDue(next, nowUtc);
    }

    /// Rings are over after 30 seconds; the rows only guard against ringing again.
    private static Task CleanupRingsAsync(IPopDbContext db, DateTime nowUtc, CancellationToken ct)
    {
        var day = nowUtc.AddDays(-1);
        return db.MeetingRings.Where(r => r.StartedAt < day).ExecuteDeleteAsync(ct);
    }

    private static DateTime? NextDue(Booking? next, DateTime nowUtc)
    {
        if (next is null) return null;
        var takeover = RoomAccess.WindowStart(next);
        var warn = takeover - RoomMetadata.TakeoverWarning;
        return warn > nowUtc ? warn : takeover > nowUtc ? takeover : null;
    }
}
