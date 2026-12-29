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
    private const int Batch = 200;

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
                        cache, scope.ServiceProvider.GetService<IHostEnvironment>()?.ContentRootPath, DateTime.UtcNow, log, stoppingToken);
                }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested) { log.LogWarning(e, "Meeting chat clean-up failed; tried again later"); }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public static async Task RunOnceAsync(IPopDbContext db, IFileAccessService? files, ChatFileCache? cache, string? contentRoot, DateTime nowUtc,
        ILogger? log, CancellationToken ct)
    {
        var cutoff = nowUtc - Keep;
        // A meeting that no longer exists has no end: its chat counts from when it was sent.
        await db.MeetingChatMessages.Where(m => m.SentAt < cutoff && (m.KeepUntil == null || m.KeepUntil < nowUtc)
            && !db.Meetings.Any(x => x.Id == m.MeetingId && x.EndAt >= cutoff)).ExecuteDeleteAsync(ct);
        await DeleteImagesAsync(db, db.MeetingChatImages.Where(i => !db.MeetingChatMessages.Any(m => m.Id == i.MessageId && m.DeletedAt == null))
            .OrderBy(i => i.CreatedAt).Take(Batch), files, cache, contentRoot, log, ct);
    }

    /// Removes the files of <paramref name="images"/>, then their rows. Stops at the first file that cannot be removed.
    public static async Task DeleteImagesAsync(IPopDbContext db, IQueryable<MeetingChatImage> images, IFileAccessService? files, ChatFileCache? cache,
        string? contentRoot, ILogger? log, CancellationToken ct)
    {
        foreach (var i in await images.AsNoTracking().ToListAsync(ct))
        {
            if (!await DeleteFilesAsync(i.Id, i.StorageServer, i.StoragePath, i.ThumbnailPath, files, cache, contentRoot, log, ct)) return;
            await db.MeetingChatImages.Where(x => x.Id == i.Id).ExecuteDeleteAsync(ct);
        }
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
