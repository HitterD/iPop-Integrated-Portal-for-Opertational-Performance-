using IPop.Application.Tickets;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Tickets;

/// Keeps iDesk Zoom bookings on iPop calendars when webhooks were missed: every night around 02:00 WIB, and shortly
/// after a start only when that is not enough (StartPassDueAsync). Each pass replaces every active user's iDesk
/// entries from 7 days ago to 84 days ahead with what iDesk lists. Also forgets processed webhook ids older than 30 days.
public sealed class IdeskCalendarWorker(IServiceScopeFactory scopes, ILogger<IdeskCalendarWorker> log) : BackgroundService
{
    private static readonly TimeSpan Wib = TimeSpan.FromHours(7);
    public const int PastDays = 7;
    /// iDesk allows at most 92 days per request, counting both ends: -7 .. +84 is 92 days.
    public const int AheadDays = 84;
    /// iDesk redelivers a failed webhook after 1 min, 5 min, 30 min and 2 h, so a shorter outage (a deploy) loses none.
    private static readonly TimeSpan LongOutage = TimeSpan.FromHours(2);
    private static readonly TimeSpan AliveEvery = TimeSpan.FromMinutes(5);
    // Two marker rows in IdeskWebhookReceipts (iDesk's own ids are UUIDs): the last good pass, and "iPop was up".
    private const string PassMarker = "ipop:calendar-pass";
    private const string AliveMarker = "ipop:calendar-alive";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(3), stoppingToken); } catch (OperationCanceledException) { return; }
        var starting = true;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!starting || await StartPassDueAsync(DateTime.UtcNow, stoppingToken)) await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning(ex, "IdeskCalendarWorker pass failed"); }
            starting = false;
            try { await WaitForNextRunAsync(stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// Sleeps until the next 02:00 WIB, noting every few minutes that iPop is up.
    private async Task WaitForNextRunAsync(CancellationToken ct)
    {
        var next = DateTime.UtcNow + UntilNextRun(DateTime.UtcNow);
        while (DateTime.UtcNow < next)
        {
            try { await MarkAliveAsync(DateTime.UtcNow, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogWarning(ex, "IdeskCalendarWorker could not note the time"); }
            var left = next - DateTime.UtcNow;
            if (left > TimeSpan.Zero) await Task.Delay(left < AliveEvery ? left : AliveEvery, ct);
        }
    }

    public Task MarkAliveAsync(DateTime utcNow, CancellationToken ct) => MarkAsync(AliveMarker, utcNow, ct);

    /// The pass after a start is skipped when a good one already ran since the last 02:00 WIB, unless iPop was down
    /// so long that iDesk has given up on some webhooks.
    public async Task<bool> StartPassDueAsync(DateTime utcNow, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var receipts = scope.ServiceProvider.GetRequiredService<IPopDbContext>().IdeskWebhookReceipts.AsNoTracking();
        var alive = await receipts.Where(r => r.EventId == AliveMarker).Select(r => (DateTime?)r.ReceivedAt).FirstOrDefaultAsync(ct);
        if (utcNow - alive > LongOutage)
        {
            // Stays due over further restarts until a pass succeeds.
            await receipts.Where(r => r.EventId == PassMarker).ExecuteDeleteAsync(ct);
            return true;
        }
        var passed = await receipts.Where(r => r.EventId == PassMarker).Select(r => (DateTime?)r.ReceivedAt).FirstOrDefaultAsync(ct);
        var lastScheduled = utcNow + UntilNextRun(utcNow) - TimeSpan.FromDays(1);
        return !(passed >= lastScheduled);
    }

    private async Task MarkAsync(string marker, DateTime at, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IPopDbContext>();
        if (await db.IdeskWebhookReceipts.Where(r => r.EventId == marker)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ReceivedAt, at), ct) > 0) return;
        db.IdeskWebhookReceipts.Add(new IdeskWebhookReceipt { EventId = marker, ReceivedAt = at });
        await db.SaveChangesAsync(ct);
    }

    /// Time until the next 02:00 WIB.
    public static TimeSpan UntilNextRun(DateTime utcNow)
    {
        var local = utcNow + Wib;
        var next = local.Date.AddHours(2);
        if (next <= local) next = next.AddDays(1);
        return next - local;
    }

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IPopDbContext>();
        var idesk = scope.ServiceProvider.GetRequiredService<IIdeskClient>();
        if (!idesk.IsConfigured) return 0;

        var started = DateTime.UtcNow;
        var cutoff = started.AddDays(-30);
        await db.IdeskWebhookReceipts.Where(r => r.ReceivedAt < cutoff).ExecuteDeleteAsync(ct);

        var today = DateOnly.FromDateTime(DateTime.UtcNow + Wib);
        var users = await db.Users.AsNoTracking().Where(u => u.IsActive).OrderBy(u => u.Nik)
            .Select(u => new { u.Id, u.Nik }).ToListAsync(ct);
        int ok = 0, failed = 0;
        var gaveUp = false;
        foreach (var u in users)
        {
            // A fresh scope per user keeps the change tracker small over a few thousand users.
            using var userScope = scopes.CreateScope();
            var sync = userScope.ServiceProvider.GetRequiredService<IdeskCalendarSync>();
            if (await sync.ResyncUserAsync(u.Id, u.Nik, today.AddDays(-PastDays), today.AddDays(AheadDays), ct)) ok++;
            else if (++failed >= 20 && ok == 0)
            {
                log.LogWarning("iDesk calendar resync stopped: iDesk did not answer for the first {Count} users", failed);
                gaveUp = true;
                break;
            }
        }
        log.LogInformation("iDesk calendar resync: {Ok} users synced, {Failed} failed", ok, failed);
        // A stray timeout is made up for the next night; more than 1 in 100 and the next start tries again.
        if (!gaveUp && failed * 100 <= users.Count) await MarkAsync(PassMarker, started, ct);
        return ok;
    }
}
