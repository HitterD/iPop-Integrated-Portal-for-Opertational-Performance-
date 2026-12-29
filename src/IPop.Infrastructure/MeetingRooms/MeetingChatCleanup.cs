using IPop.Application.Files;
using IPop.Application.MeetingRooms;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.MeetingRooms;

/// Every 10 minutes: removes the chat of meetings that ended over 30 days ago, recorded or not, and the picture files of
/// messages that are gone or deleted. A picture's row goes only once its files are gone, so a file server that is down just
/// postpones it.
public sealed class MeetingChatCleanup(IServiceScopeFactory scopes, ILogger<MeetingChatCleanup> log, ChatFileCache? cache = null) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Keep = TimeSpan.FromDays(MeetingChat.KeepDays);
    internal const int Batch = 200;
    /// This many files in a row that cannot be removed: the file server is down, the rest waits for the next pass.
    internal const int MaxFailuresInRow = 5;

    /// Where the next pass goes on (picture id). Without it, files that never go would come first in every pass and keep the
    /// ones behind them waiting forever. Lost on a restart, which only starts the round again.
    public sealed class Position { public Guid After { get; set; } }
    private readonly Position position = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            using var timer = new PeriodicTimer(Interval);
            do
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await RunOnceAsync(scope.ServiceProvider.GetRequiredService<IPopDbContext>(), scope.ServiceProvider.GetService<IFileAccessService>(),
                        cache, scope.ServiceProvider.GetService<IHostEnvironment>()?.ContentRootPath, DateTime.UtcNow, log, stoppingToken, position);
                }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested) { log.LogWarning(e, "Meeting chat clean-up failed; tried again later"); }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public static async Task RunOnceAsync(IPopDbContext db, IFileAccessService? files, ChatFileCache? cache, string? contentRoot, DateTime nowUtc,
        ILogger? log, CancellationToken ct, Position? position = null)
    {
        var cutoff = nowUtc - Keep;
        // A meeting that no longer exists has no end: its chat counts from when it was sent.
        await db.MeetingChatMessages.Where(m => m.SentAt < cutoff && (m.KeepUntil == null || m.KeepUntil < nowUtc)
            && !db.Meetings.Any(x => x.Id == m.MeetingId && x.EndAt >= cutoff)).ExecuteDeleteAsync(ct);
        position ??= new();
        var after = position.After;
        var last = await DeleteImagesAsync(db, db.MeetingChatImages
            .Where(i => i.Id > after && !db.MeetingChatMessages.Any(m => m.Id == i.MessageId && m.DeletedAt == null))
            .OrderBy(i => i.Id).Take(Batch), files, cache, contentRoot, log, ct);
        position.After = last ?? Guid.Empty;   // null: the end was reached, start over next time
    }

    /// Removes the files of <paramref name="images"/>, then their rows. A file that cannot be removed is passed over; after
    /// <see cref="MaxFailuresInRow"/> in a row it stops. Returns the picture to go on after, null when all were tried.
    public static async Task<Guid?> DeleteImagesAsync(IPopDbContext db, IQueryable<MeetingChatImage> images, IFileAccessService? files, ChatFileCache? cache,
        string? contentRoot, ILogger? log, CancellationToken ct)
    {
        var rows = await images.AsNoTracking().ToListAsync(ct);
        var failed = 0;
        foreach (var i in rows)
        {
            if (await DeleteFilesAsync(i.Id, i.StorageServer, i.StoragePath, i.ThumbnailPath, files, cache, contentRoot, log, ct))
            {
                failed = 0;
                await db.MeetingChatImages.Where(x => x.Id == i.Id).ExecuteDeleteAsync(ct);
            }
            else if (++failed >= MaxFailuresInRow) return i.Id;
        }
        return rows.Count == Batch ? rows[^1].Id : null;
    }

    public static async Task<bool> DeleteFilesAsync(Guid id, string server, string path, string? thumbnail, IFileAccessService? files,
        ChatFileCache? cache, string? contentRoot, ILogger? log, CancellationToken ct)
    {
        cache?.Remove(new ChatAttachment { FileName = "", MimeType = "", SynologyServer = server, SynologyPath = path, ThumbnailPath = thumbnail });
        foreach (var p in new[] { thumbnail, path }.Where(p => !string.IsNullOrEmpty(p)).Distinct())
            if (!await ChatAttachmentGcWorker.DeleteFileAsync(id, server, p!, files, contentRoot,
                    log ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, ct)) return false;
        return true;
    }
}
