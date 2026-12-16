using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Calendar.External;

/// Re-imports every valid connected calendar account about every 10 minutes (#110). Registered only when
/// Workers:Outbound is true (prod), like the iDesk calendar worker. Invalid accounts are skipped until the user
/// reconnects; one account failing never stops the others. The API runs as one replica, so no leader lock.
public sealed class ExternalCalendarSyncWorker(IServiceScopeFactory scopes, ILogger<ExternalCalendarSyncWorker> log) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
    /// An account synced more recently than this (connect, Sync now) waits for the next pass.
    public static readonly TimeSpan MinAge = TimeSpan.FromMinutes(8);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning(ex, "External calendar sync pass failed"); }
            try { await Task.Delay(Interval, stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        List<Guid> due;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IPopDbContext>();
            var cutoff = DateTime.UtcNow - MinAge;
            due = await db.ExternalCalendarAccounts.AsNoTracking()
                .Where(a => !a.IsInvalid && (a.LastSyncedAt == null || a.LastSyncedAt < cutoff) && a.User.IsActive)
                .OrderBy(a => a.LastSyncedAt).Select(a => a.Id).ToListAsync(ct);
        }
        int synced = 0, invalid = 0, failed = 0;
        foreach (var id in due)
        {
            using var scope = scopes.CreateScope();
            var sync = scope.ServiceProvider.GetRequiredService<ExternalCalendarSync>();
            try
            {
                switch (await sync.SyncAsync(id, ct))
                {
                    case ExternalSyncOutcome.Synced: synced++; break;
                    case ExternalSyncOutcome.Invalid: invalid++; break;
                    case ExternalSyncOutcome.Failed: failed++; break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { failed++; log.LogWarning(ex, "External calendar account {Account} sync threw", id); }
        }
        if (due.Count > 0) log.LogInformation("External calendars: {Synced} synced, {Invalid} rejected, {Failed} failed", synced, invalid, failed);
        return synced;
    }
}
