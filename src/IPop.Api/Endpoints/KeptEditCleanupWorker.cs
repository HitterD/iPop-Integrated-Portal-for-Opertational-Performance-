using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// <summary>
/// Removes kept ONLYOFFICE copies 30 days after the refused save; the Document Server itself never does. Only copies in this
/// database: staging and production share one Document Server, so its own list also holds copies that are not ours. A
/// document that is open, or was opened in the last day, is left for a later pass.
/// </summary>
public sealed class KeptEditCleanupWorker(IServiceScopeFactory scopes, ILogger<KeptEditCleanupWorker> logger, TimeProvider? clock = null) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    /// An editor gets a new config at least once a day (OnlyOfficeEndpoints.ConfigTokenLifetime).
    private static readonly TimeSpan RecentlyOpened = TimeSpan.FromDays(2);
    /// How long "it was saved" or "it expired" can still be answered after the copy is gone.
    private static readonly TimeSpan KeepAnswer = TimeSpan.FromDays(90);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval);
            await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken);
            do
            {
                try { await RunOnceAsync(stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError("Kept copies clean-up failed: {Error}", ChatLogText.Failure(ex)); }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    /// <summary>One pass; returns how many copies were removed.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IPopDbContext>();
        var kept = scope.ServiceProvider.GetRequiredService<KeptEdits>();
        var office = scope.ServiceProvider.GetRequiredService<OnlyOfficeCommands>();
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var refusedBefore = KeptEdits.ExpiredBefore(now);
        var openedBefore = now - RecentlyOpened;
        var due = await db.KeptEdits.AsNoTracking()
            .Where(k => k.ClosedAt == null && k.RefusedAt < refusedBefore && (k.OpenedAt == null || k.OpenedAt < openedBefore))
            .OrderBy(k => k.RefusedAt).Select(k => new { k.Id, k.DocKey }).ToListAsync(ct);
        var removed = 0;
        try
        {
            foreach (var k in due)
            {
                if (await office.IsOpenAsync(k.DocKey, ct)) continue;
                await office.DeleteCopyAsync(k.DocKey, ct);
                await kept.GoneAsync(k.Id, KeptEditStates.Expired, ct);
                removed++;
            }
        }
        catch (HttpRequestException ex) { logger.LogWarning("Kept copies clean-up stopped, {Left} left: {Error}", due.Count - removed, ChatLogText.Failure(ex)); }
        var closedBefore = now - KeepAnswer;
        await db.KeptEdits.Where(k => k.ClosedAt < closedBefore).ExecuteDeleteAsync(ct);
        if (removed > 0) logger.LogInformation("Removed {Count} kept ONLYOFFICE copies older than {Days} days", removed, KeptEdits.Retention.TotalDays);
        return removed;
    }
}
