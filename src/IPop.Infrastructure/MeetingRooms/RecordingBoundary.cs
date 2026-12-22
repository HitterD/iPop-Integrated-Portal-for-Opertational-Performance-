using System.Collections.Concurrent;
using IPop.Core.Entities;
using IPop.Infrastructure.Calls;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.MeetingRooms;

/// An accepted StopEgress is not proof: only a terminal response releases the physical room's recording slot.
public static class RecordingBoundary
{
    public static bool Terminal(string status) => status is "EGRESS_COMPLETE" or "EGRESS_LIMIT_REACHED" or "EGRESS_FAILED" or "EGRESS_ABORTED";
    public static bool Belongs(MeetingRoomMedia media, MeetingRecording row, LiveKitEgressInfo info) =>
        row.MeetingId is { } id && info.Room == media.Room(row.RoomKey, id);

    /// How long LiveKit must keep answering "unknown egress" before a recording counts as lost.
    public static readonly TimeSpan LostGrace = TimeSpan.FromMinutes(3);
    /// MeetingRecording.Error of a Processing row whose Egress is gone together with its data; the worker fails it.
    public const string LostData = "egress data lost";
    // Since when LiveKit has not known a recording's egress. Per process: a restart only starts the wait again.
    private static readonly ConcurrentDictionary<Guid, DateTime> LostSince = new();

    /// Egress state of a recording, remembering since when it is unknown. A failed call proves nothing: the wait restarts.
    public static async Task<LiveKitEgressInfo?> LookUpAsync(ILiveKitEgress egress, MeetingRecording row, DateTime now, CancellationToken ct)
    {
        LiveKitEgressInfo? info;
        try { info = await egress.GetAsync(row.EgressId, ct); }
        catch { LostSince.TryRemove(row.Id, out _); throw; }
        if (info is null) LostSince.TryAdd(row.Id, now);
        else LostSince.TryRemove(row.Id, out _);
        return info;
    }

    public static bool IsLost(MeetingRecording row, DateTime now) =>
        LostSince.TryGetValue(row.Id, out var since) && now - since >= LostGrace;

    /// Frees the slot of a lost recording nobody needs any more. StopEgress asks the recorder itself before LiveKit's data:
    /// success = it still runs (and now ends, which brings its data back), 404 = no recorder has it. Other errors throw.
    public static async Task<bool> ReleaseLostAsync(IPopDbContext db, ILiveKitEgress egress, MeetingRecording row, DateTime now, CancellationToken ct)
    {
        if (!IsLost(row, now)) return false;
        try { await egress.StopAsync(row.EgressId, ct); return false; }
        catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { }
        row.Status = MeetingRecordingStatus.Processing;
        row.Error = LostData;
        row.EndedAt ??= now;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public static void Forget(MeetingRecording row) => LostSince.TryRemove(row.Id, out _);

    /// A lost Egress id may mean the remote start succeeded before our process died. List the booking room's
    /// Egress jobs, stop each nonterminal job, and re-query: only an authoritative terminal/empty list releases it.
    public static async Task<bool> ReconcileInterruptedAsync(IPopDbContext db, ILiveKitEgress? egress, MeetingRoomMedia media,
        MeetingRecording row, DateTime now, CancellationToken ct)
    {
        if (row.Status != MeetingRecordingStatus.Recording || row.StartedAt >= now - MeetingRecordingWorker.StartGrace
            || row.MeetingId is not { } id || egress is not { IsConfigured: true }) return false;
        try
        {
            var room = media.Room(row.RoomKey, id);
            var jobs = await egress.ListForRoomAsync(room, ct);
            if (jobs.Any(j => !Belongs(media, row, j.Info) || string.IsNullOrWhiteSpace(j.Id))) return false;
            foreach (var job in jobs.Where(j => !Terminal(j.Info.Status)))
                await egress.StopAsync(job.Id, ct);
            var confirmed = await egress.ListForRoomAsync(room, ct);
            if (confirmed.Any(j => !Belongs(media, row, j.Info) || !Terminal(j.Info.Status))) return false;
            row.Status = MeetingRecordingStatus.Failed;
            row.Error = "start interrupted; room egress cessation confirmed";
            row.EndedAt ??= now;
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    public static async Task<bool> EndPreviousAsync(IPopDbContext db, ILiveKitEgress? egress, MeetingRoomMedia media,
        string key, Guid? current, DateTime now, CancellationToken ct)
    {
        var rows = await db.MeetingRecordings.Where(r => r.RoomKey == key && r.MeetingId != current
            && (r.Status == MeetingRecordingStatus.Recording || r.Status == MeetingRecordingStatus.Processing)).ToListAsync(ct);
        foreach (var row in rows)
        {
            if (string.IsNullOrEmpty(row.EgressId))
            {
                if (!await ReconcileInterruptedAsync(db, egress, media, row, now, ct)) return false;
                continue;
            }
            if (row.Status == MeetingRecordingStatus.Processing && row.Error == LostData) continue;
            if (egress is not { IsConfigured: true }) return false;
            try
            {
                var info = await LookUpAsync(egress, row, now, ct);
                // Lost data must not keep the next booking out of the room for good.
                if (info is null && (row.Status == MeetingRecordingStatus.Processing ? IsLost(row, now)
                    : await ReleaseLostAsync(db, egress, row, now, ct))) continue;
                if (info is null || !Belongs(media, row, info))
                {
                    // A copied recording of a different namespace is quarantined: never stop its Egress.
                    if (info?.Room is { } room && media.Parse(room) is null) continue;
                    return false;
                }
                if (!Terminal(info.Status))
                {
                    await egress.StopAsync(row.EgressId, ct);
                    info = await egress.GetAsync(row.EgressId, ct);
                }
                if (info is null || !Belongs(media, row, info) || !Terminal(info.Status)) return false;
                if (row.Status == MeetingRecordingStatus.Recording)
                {
                    row.Status = MeetingRecordingStatus.Processing;
                    row.EndedAt ??= now;
                    await db.SaveChangesAsync(ct);
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested) { return false; }
        }
        return true;
    }
}
