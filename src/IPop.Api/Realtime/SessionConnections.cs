using System.Collections.Concurrent;
using System.Security.Claims;
using IPop.Infrastructure.Auth;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Realtime;

/// Every open hub connection on this server with the sign-in it was opened with. The access token is only checked when a
/// connection opens, so a lock, deactivation or revoked session would otherwise leave it receiving until the tab closed.
public sealed class SessionConnections : IHubFilter
{
    private readonly ConcurrentDictionary<string, (Guid UserId, Guid? Family, HubCallerContext Context)> open = new();

    internal int Count => open.Count;

    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        var user = context.Context.User;
        if (Guid.TryParse(user?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user?.FindFirst("sub")?.Value, out var userId))
            open[context.Context.ConnectionId] = (userId,
                Guid.TryParse(user!.FindFirst(AccessTokenGuard.SessionClaim)?.Value, out var f) ? f : null, context.Context);
        // SignalR calls no OnDisconnectedAsync for a connection whose OnConnectedAsync threw.
        try { await next(context); }
        catch { open.TryRemove(context.Context.ConnectionId, out _); throw; }
    }

    public async Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
    {
        open.TryRemove(context.Context.ConnectionId, out _);
        await next(context, exception);
    }

    /// Closes the connections whose sign-in is over. Same rule as AccessTokenGuard, in two queries for everyone.
    public async Task<int> CloseEndedAsync(IPopDbContext db, DateTime now, CancellationToken ct)
    {
        var all = open.ToArray();
        if (all.Length == 0) return 0;
        var userIds = all.Select(c => c.Value.UserId).Distinct().ToList();
        var families = all.Select(c => c.Value.Family).OfType<Guid>().Distinct().ToList();
        var users = (await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).Select(u => new { u.Id, u.IsActive, u.LockedUntil }).ToListAsync(ct))
            .Where(u => AccessTokenGuard.AccountUsable(u.IsActive, u.LockedUntil, now)).Select(u => u.Id).ToHashSet();
        var live = (await db.AuthSessions.AsNoTracking()
                .Where(s => s.FamilyId != null && families.Contains(s.FamilyId.Value) && s.RevokedAt == null && s.ExpiresAt > now)
                .Select(s => new { s.UserId, Family = s.FamilyId!.Value }).ToListAsync(ct))
            .Select(s => (s.UserId, s.Family)).ToHashSet();
        var ended = 0;
        foreach (var (_, c) in all)
        {
            if (users.Contains(c.UserId) && (c.Family is not { } f || live.Contains((c.UserId, f)))) continue;
            c.Context.Abort();
            ended++;
        }
        return ended;
    }
}

/// Runs on every server (each knows only its own connections), so it needs no message between them and no call in the
/// places that end a session.
public sealed class SessionConnectionsWorker(SessionConnections connections, IServiceScopeFactory scopes, ILogger<SessionConnectionsWorker> log) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, stoppingToken);
                using var scope = scopes.CreateScope();
                var ended = await connections.CloseEndedAsync(scope.ServiceProvider.GetRequiredService<IPopDbContext>(), DateTime.UtcNow, stoppingToken);
                if (ended > 0) log.LogInformation("Closed {Count} live connection(s) whose session ended.", ended);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex) { log.LogWarning(ex, "Closing connections of ended sessions failed; will retry."); }
        }
    }
}
