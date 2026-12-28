using IPop.Application.Files;
using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Application.Notifications;
using IPop.Application.Settings;
using IPop.Core.Entities;
using IPop.Infrastructure.Calls;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.MeetingRooms;

/// Every 15 s: finished Egress recordings go from the spool folder to the NAS and their viewers are told.
/// Once a night (02:30 local): recordings past the retention days leave the NAS, and so do deleted ones whose immediate
/// NAS delete failed (they keep their NasPath).
public sealed class MeetingRecordingWorker(IServiceProvider services, ILogger<MeetingRecordingWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var lastPurge = DateOnly.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await FinishAsync(services, stoppingToken, log); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogWarning(e, "Meeting recording finish pass failed"); }

            // A finish failure must not prevent the independent nightly retention pass.
            var local = DateTime.Now;
            if (local.TimeOfDay >= new TimeSpan(2, 30, 0) && DateOnly.FromDateTime(local) != lastPurge)
            {
                try
                {
                    await PurgeAsync(services, DateTime.UtcNow, stoppingToken, log);
                    lastPurge = DateOnly.FromDateTime(local);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception e) { log.LogWarning(e, "Meeting recording purge pass failed"); }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    public static async Task<int> FinishAsync(IServiceProvider sp, CancellationToken ct, ILogger<MeetingRecordingWorker>? logger = null,
        DateTime? nowUtc = null)
    {
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IPopDbContext>();
        var egress = scope.ServiceProvider.GetRequiredService<ILiveKitEgress>();
        var rooms = scope.ServiceProvider.GetRequiredService<ILiveKitRoomAdmin>();
        var tracker = scope.ServiceProvider.GetService<RoomOccupancyTracker>() ?? new RoomOccupancyTracker();
        var nas = scope.ServiceProvider.GetRequiredService<IFileAccessService>();
        var notify = scope.ServiceProvider.GetRequiredService<INotificationGatewayService>();
        var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var spool = config["MeetingRooms:SpoolDir"] ?? @"F:\ipop-data\recordings-spool";
        var nasRoot = (config["MeetingRooms:NasFolder"] ?? "/sja/SJA SPJ/ICT/recordings").TrimEnd('/');
        var media = scope.ServiceProvider.GetService<MeetingRoomMedia>() ?? new MeetingRoomMedia(config);
        var done = 0;
        var now = nowUtc ?? DateTime.UtcNow;

        var open = await db.MeetingRecordings.Include(r => r.Viewers)
            .Where(r => r.Status == MeetingRecordingStatus.Recording || r.Status == MeetingRecordingStatus.Processing)
            .ToListAsync(ct);
        foreach (var row in open)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Reconcile lost remote-start responses before booking-boundary checks, never assume an empty id is stopped.
                if (string.IsNullOrEmpty(row.EgressId) && row.Status == MeetingRecordingStatus.Recording)
                {
                    if (await RecordingBoundary.ReconcileInterruptedAsync(db, egress, media, row, now, ct))
                    {
                        DeleteSpool(spool, row);
                        await ClearBannerAsync(db, rooms, tracker, row, ct, media);
                        done++;
                    }
                    continue;
                }
                var info = string.IsNullOrEmpty(row.EgressId) ? null : await RecordingBoundary.LookUpAsync(egress, row, now, ct);
                if (info is not null && !RecordingBoundary.Belongs(media, row, info)) continue; // copied foreign Egress
                if (info is null && !string.IsNullOrEmpty(row.EgressId) && row.Status == MeetingRecordingStatus.Recording)
                {
                    // LiveKit lost this recording's data: the row would hold a recorder slot of every room for ever.
                    if (RecordingBoundary.IsLost(row, now) && await NobodyRecordedAsync(db, rooms, tracker, media, spool, row, now, ct)
                        && await RecordingBoundary.ReleaseLostAsync(db, egress, row, now, ct))
                    {
                        logger?.LogWarning("Meeting recording {RecordingId}: LiveKit lost its data and no recorder has it", row.Id);
                        await ClearBannerAsync(db, rooms, tracker, row, ct, media);
                    }
                    continue;
                }
                if (info is null && row.Error == RecordingBoundary.LostData && row.EndedAt <= now - RecordingBoundary.LostGrace)
                {
                    // Its data did not come back. A spool file stays: it may be the only copy.
                    row.Status = MeetingRecordingStatus.Failed;
                    await db.SaveChangesAsync(ct);
                    RecordingBoundary.Forget(row);
                    logger?.LogWarning("Meeting recording {RecordingId} failed: egress data lost, spool file {SpoolPath} kept if it exists", row.Id, row.SpoolPath);
                    await NotifyFailedAsync(notify, row, ct);
                    done++;
                    continue;
                }
                if (info is null && !string.IsNullOrEmpty(row.EgressId)
                    && !(row.Status == MeetingRecordingStatus.Processing && row.EndedAt < now - UploadTimeout)) continue;
                if (row.MeetingId is { } bookingId && row.Status == MeetingRecordingStatus.Recording)
                {
                    var current = (await IPop.Infrastructure.Hall.RoomAccess.BookingsAsync(db, row.RoomKey, now, tracker.Snapshot(row.RoomKey, now), ct)).Current;
                    if (current?.MeetingId != bookingId)
                    {
                        if (!await RecordingBoundary.EndPreviousAsync(db, egress, media, row.RoomKey, current?.MeetingId, now, ct)) continue;
                        info = await egress.GetAsync(row.EgressId, ct);
                    }
                }
                // Egress finished but the NAS has not taken the file for 6 h (NAS maintenance, network). The spool file is
                // the ONLY copy, so it is never given up on: keep it and keep retrying, and tell the admins once.
                // A row with no file at all (Egress never wrote one) is the only "upload timed out" failure left.
                if (row.Status == MeetingRecordingStatus.Processing && row.EndedAt is { } ended && ended < now - UploadTimeout)
                {
                    var spoolFile = string.IsNullOrEmpty(row.SpoolPath) ? null : RecordingPaths.LocalFile(spool, row.SpoolPath);
                    if (spoolFile is null || !File.Exists(spoolFile))
                    {
                        row.Status = MeetingRecordingStatus.Failed; row.Error = "upload timed out";
                        await db.SaveChangesAsync(ct);
                        await NotifyFailedAsync(notify, row, ct);
                        done++;
                        continue;
                    }
                    if (row.Error != UploadDelayed)
                    {
                        row.Error = UploadDelayed;
                        await db.SaveChangesAsync(ct);
                        await notify.PublishInternalAsync("meetings", "meeting.recording.upload_delayed", "Recording not on the NAS yet",
                            $"The recording of {row.Title} finished {(int)(now - ended).TotalHours} h ago and still could not be copied to the NAS. "
                            + "It is kept on the server and retried automatically; check the NAS connection.",
                            new NotificationTarget(Role: "Admin"), targetUrl: "/admin", ct: ct);
                    }
                }
                if (string.IsNullOrEmpty(row.EgressId)) continue;
                if (row.Status == MeetingRecordingStatus.Recording)
                {
                    var participants = await rooms.ListAsync(media.Room(row.RoomKey, row.MeetingId ?? Guid.Empty), ct);
                    var viewers = row.Viewers.Select(v => v.UserId).ToHashSet();
                    foreach (var participant in participants)
                    {
                        if (participant.Identity.StartsWith("EG_", StringComparison.Ordinal)
                            || !Guid.TryParse(participant.Identity, out var userId) || !viewers.Add(userId)) continue;
                        var booking = (await IPop.Infrastructure.Hall.RoomAccess.BookingsAsync(db, row.RoomKey, now,
                            tracker.Snapshot(row.RoomKey, now), ct)).Current;
                        if (booking?.MeetingId != row.MeetingId || !IPop.Infrastructure.Hall.RoomAccess.MayEnter(
                            await IPop.Infrastructure.Hall.RoomAccess.RoleAsync(db, booking, userId, ct))) continue;
                        row.Viewers.Add(new MeetingRecordingViewer { RecordingId = row.Id, UserId = userId });
                    }
                    await db.SaveChangesAsync(ct);
                }
                if (info is null) continue;
                // Egress ended on its own (abort, failure, limit) while the room still shows "Recording · started by …":
                // clear the banner, or everyone keeps seeing it and Stop answers 404.
                if (row.Status == MeetingRecordingStatus.Recording && info.Status is "EGRESS_FAILED" or "EGRESS_ABORTED" or "EGRESS_COMPLETE" or "EGRESS_LIMIT_REACHED")
                    await ClearBannerAsync(db, rooms, tracker, row, ct, media);
                if (info.Status is "EGRESS_FAILED" or "EGRESS_ABORTED")
                {
                    row.Status = MeetingRecordingStatus.Failed; row.Error = info.Error; row.EndedAt ??= now;
                    await db.SaveChangesAsync(ct);
                    DeleteSpool(spool, row);
                    await NotifyFailedAsync(notify, row, ct);
                    done++;
                    continue;
                }
                if (info.Status is not ("EGRESS_COMPLETE" or "EGRESS_LIMIT_REACHED")) continue;
                // Egress is done: leave "Recording" now, before the upload, so the room's single recording slot
                // (unique filtered index) frees up even while the NAS is slow or offline.
                if (row.Status == MeetingRecordingStatus.Recording)
                {
                    row.Status = MeetingRecordingStatus.Processing; row.EndedAt ??= now;
                    await db.SaveChangesAsync(ct);
                }

                if (!nas.HasServiceAccount || string.IsNullOrEmpty(row.SpoolPath)) continue;
                var local = RecordingPaths.LocalFile(spool, row.SpoolPath);
                if (local is null) continue;
                if (!File.Exists(local)) continue;   // the container may still be flushing; try next pass
                var dir = $"{nasRoot}/{Path.GetDirectoryName(row.SpoolPath)!.Replace('\\', '/')}";
                var file = Path.GetFileName(row.SpoolPath);
                if (RecordingPaths.NasFile(nasRoot, $"{dir}/{file}") is null) continue;
                // One upload at a time per pass: a multi-GB file on a slow link must not hold back the other rooms for
                // the whole 30-minute transfer timeout more than once per pass.
                await using (var fs = File.OpenRead(local))
                    await nas.UploadAsServiceAsync(dir, file, fs, ct);
                var nasPath = $"{dir}/{file}";
                long? size = info.Size;
                int? duration = info.DurationNs is { } ns ? (int)(ns / 1_000_000_000) : null;
                var endedAt = row.EndedAt ?? now;
                // Conditional: someone may have deleted the recording while it uploaded. A plain save would turn that
                // Deleted row back into Ready.
                var became = await db.MeetingRecordings
                    .Where(r => r.Id == row.Id && r.Status == MeetingRecordingStatus.Processing)
                    .ExecuteUpdateAsync(u => u.SetProperty(r => r.NasPath, nasPath).SetProperty(r => r.SizeBytes, size)
                        .SetProperty(r => r.DurationSeconds, duration).SetProperty(r => r.EndedAt, endedAt)
                        .SetProperty(r => r.Error, (string?)null)
                        .SetProperty(r => r.Status, MeetingRecordingStatus.Ready), ct);
                db.Entry(row).State = EntityState.Detached;
                File.Delete(local);
                if (became == 0)
                {
                    // Deleted meanwhile: record the file on the row so the nightly purge removes it if this fails.
                    await db.MeetingRecordings.Where(r => r.Id == row.Id && r.Status == MeetingRecordingStatus.Deleted)
                        .ExecuteUpdateAsync(u => u.SetProperty(r => r.NasPath, nasPath), ct);
                    await nas.DeleteAsServiceAsync(nasPath, ct);
                    await db.MeetingRecordings.Where(r => r.Id == row.Id && r.Status == MeetingRecordingStatus.Deleted)
                        .ExecuteUpdateAsync(u => u.SetProperty(r => r.NasPath, (string?)null), ct);
                    continue;
                }
                await notify.PublishInternalAsync("meetings", "meeting.recording.ready", "Recording ready",
                    $"{row.Title} ({HallBooking.NameOf(row.RoomKey)}) can be watched now.",
                    new NotificationTarget(UserIds: row.Viewers.Select(v => v.UserId).ToList()),
                    targetUrl: $"/calls?tab=rooms&recording={row.Id}", ct: ct);
                done++;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger?.LogWarning(e, "Meeting recording {RecordingId} finish failed", row.Id);
                // Do not let unsaved changes from this row leak into another row's save.
                db.Entry(row).State = EntityState.Unchanged;
                foreach (var viewer in db.ChangeTracker.Entries<MeetingRecordingViewer>()
                    .Where(e => e.Entity.RecordingId == row.Id && e.State == EntityState.Added).ToList())
                    viewer.State = EntityState.Detached;
            }
        }
        return done;
    }

    /// A Recording row without an Egress id older than this was never started (the start request died midway).
    public static readonly TimeSpan StartGrace = TimeSpan.FromMinutes(2);
    /// A finished recording that has not reached the NAS this long after it ended: admins are told (once), and the
    /// upload keeps being retried. Only a row with no spool file left fails.
    public static readonly TimeSpan UploadTimeout = TimeSpan.FromHours(6);
    public const string UploadDelayed = "upload delayed";

    /// The booking is over, or its room is empty. The Redis that lost the Egress data also lost the participant list, so an
    /// empty list alone is not believed while the recorder is still writing its file.
    private static async Task<bool> NobodyRecordedAsync(IPopDbContext db, ILiveKitRoomAdmin rooms, RoomOccupancyTracker tracker,
        MeetingRoomMedia media, string spool, MeetingRecording row, DateTime now, CancellationToken ct)
    {
        var current = (await IPop.Infrastructure.Hall.RoomAccess.BookingsAsync(db, row.RoomKey, now, tracker.Snapshot(row.RoomKey, now), ct)).Current;
        if (current?.MeetingId != row.MeetingId) return true;
        var people = await rooms.ListAsync(media.Room(row.RoomKey, row.MeetingId ?? Guid.Empty), ct);
        if (people.Any(p => !p.Identity.StartsWith("EG_", StringComparison.Ordinal))) return false;
        var file = string.IsNullOrEmpty(row.SpoolPath) ? null : RecordingPaths.LocalFile(spool, row.SpoolPath);
        return file is null || !File.Exists(file) || File.GetLastWriteTimeUtc(file) <= now - RecordingBoundary.LostGrace;
    }

    /// A failed recording's partial file in the spool folder is of no use: remove it (best effort).
    private static void DeleteSpool(string spool, MeetingRecording row)
    {
        if (string.IsNullOrEmpty(row.SpoolPath)) return;
        try
        {
            var local = RecordingPaths.LocalFile(spool, row.SpoolPath);
            if (File.Exists(local)) File.Delete(local);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
    }

    /// Rewrites the room metadata without this recording (the booking info stays). Best effort: the room may be gone.
    private static Task ClearBannerAsync(IPopDbContext db, ILiveKitRoomAdmin rooms, RoomOccupancyTracker tracker, MeetingRecording row,
        CancellationToken ct, MeetingRoomMedia media) =>
        RoomMetadata.PublishAsync(db, rooms, tracker, row.RoomKey, DateTime.UtcNow, ct, endedRecordingId: row.Id, mediaRooms: media);

    private static Task NotifyFailedAsync(INotificationGatewayService notify, MeetingRecording row, CancellationToken ct) =>
        notify.PublishInternalAsync("meetings", "meeting.recording.failed", "Recording failed",
            $"The server recording of {row.Title} could not be saved.", new NotificationTarget(UserId: row.StartedById),
            targetUrl: "/calls?tab=rooms", ct: ct);

    public static async Task<int> PurgeAsync(IServiceProvider sp, DateTime nowUtc, CancellationToken ct, ILogger<MeetingRecordingWorker>? logger = null)
    {
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IPopDbContext>();
        var nas = scope.ServiceProvider.GetRequiredService<IFileAccessService>();
        var days = await scope.ServiceProvider.GetRequiredService<ISettings>().GetAsync(SettingKeys.MeetingRoomsRetentionDays, 90, ct);
        var cutoff = nowUtc.AddDays(-Math.Max(1, days));
        // Failed recordings that never reached the NAS have no file to remove: they simply leave the lists.
        var stale = await db.MeetingRecordings
            .Where(r => r.NasPath == null && r.Status == MeetingRecordingStatus.Failed && r.StartedAt < cutoff)
            .ToListAsync(ct);
        foreach (var r in stale) r.Status = MeetingRecordingStatus.Deleted;
        if (stale.Count > 0) await db.SaveChangesAsync(ct);
        foreach (var r in stale) await MeetingRecordingService.DeleteChatAsync(db, r.Id, ct);
        // Chat of any recording already Deleted (e.g. its delete-time cleanup did not finish) goes too.
        await db.MeetingChatMessages.Where(m => m.RecordingId != null
            && db.MeetingRecordings.Any(r => r.Id == m.RecordingId && r.Status == MeetingRecordingStatus.Deleted)).ExecuteDeleteAsync(ct);
        var deleted = stale.Count;
        if (!nas.HasServiceAccount) return deleted;
        var rows = await db.MeetingRecordings
            .Where(r => r.NasPath != null && (r.Status == MeetingRecordingStatus.Deleted
                || ((r.Status == MeetingRecordingStatus.Ready || r.Status == MeetingRecordingStatus.Failed) && r.StartedAt < cutoff)))
            .ToListAsync(ct);
        foreach (var r in rows)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var config = scope.ServiceProvider.GetService<IConfiguration>();
                var path = RecordingPaths.NasFile(config?["MeetingRooms:NasFolder"] ?? "/sja/SJA SPJ/ICT/recordings", r.NasPath);
                if (path is null) continue; // quarantine: retain NasPath, never claim deletion succeeded
                await nas.DeleteAsServiceAsync(path, ct);
                r.NasPath = null;
                r.Status = MeetingRecordingStatus.Deleted;
                await db.SaveChangesAsync(ct);
                await MeetingRecordingService.DeleteChatAsync(db, r.Id, ct);
                deleted++;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger?.LogWarning(e, "Meeting recording {RecordingId} purge failed", r.Id);
                db.Entry(r).State = EntityState.Unchanged;
            }
        }
        return deleted;
    }
}
