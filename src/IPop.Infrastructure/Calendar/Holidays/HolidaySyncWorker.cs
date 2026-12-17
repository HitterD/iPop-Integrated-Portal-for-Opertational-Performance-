using IPop.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Calendar.Holidays;

/// Syncs Google's public holiday calendar once a day (only with Workers:Outbound). Shortly after start it syncs when it never did or the
/// last good sync is over a day old; then it checks every hour, so a failed sync is retried hourly and a good one runs again after 24 h.
public sealed class HolidaySyncWorker(IServiceScopeFactory scopes, ILogger<HolidaySyncWorker> log) : BackgroundService
{
    public static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Tick = TimeSpan.FromHours(1);
    public static readonly TimeSpan Every = TimeSpan.FromHours(24);

    /// Due when never synced, or the last good sync is a day old and nothing was tried in the last hour.
    public static bool IsDue(HolidaySyncStatus s, DateTime nowUtc) =>
        (s.LastSyncedAt is null || nowUtc - s.LastSyncedAt >= Every)
        && (s.LastAttemptAt is null || nowUtc - s.LastAttemptAt >= Tick - TimeSpan.FromMinutes(1));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(StartDelay, stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning(ex, "Holiday sync pass failed"); }
            try { await Task.Delay(Tick, stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }

    public async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IPopDbContext>();
        if (!IsDue(await HolidaySyncService.StatusAsync(db, ct), DateTime.UtcNow)) return false;
        var result = await scope.ServiceProvider.GetRequiredService<HolidaySyncService>().SyncAsync(ct);
        return result.Ok;
    }
}
