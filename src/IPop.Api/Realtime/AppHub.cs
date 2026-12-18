using IPop.Api.Presence;
using IPop.Application.Realtime;
using Microsoft.AspNetCore.SignalR;

namespace IPop.Api.Realtime;

/// The single hub (/hubs/app). Every connection joins its user group so IRealtime.ToUserAsync
/// reaches all of that user's tabs; conversation groups are joined by module hub methods.
public class AppHub(PresenceConnections connections, IConfiguration config, ILogger<AppHub> log) : Hub
{
    public override async Task OnConnectedAsync()
    {
        // Joined before the client can call anything, so a marked (?idOnly=1) tab never sees a legacy event.
        var decision = PresenceLegacyPolicy.OnConnect(config, IsAdmin, HasIdOnlyMarker());
        if (decision.Join) await Groups.AddToGroupAsync(Context.ConnectionId, RealtimeEvents.PresenceLegacyGroup);
        log.LogDebug("presence-legacy on connect: {Join} ({Reason})", decision.Join, decision.Reason);
        var nik = Context.User?.FindFirst("nik")?.Value;
        if (!string.IsNullOrEmpty(nik))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, RealtimeEvents.UserGroup(nik));
            connections.Connected(nik);
        }
        await base.OnConnectedAsync();
    }

    /// Backup for the ?idOnly=1 marker (and the opt-out of clients from step C): leave the legacy group. Per
    /// connection; the client calls it after every (re)connect. Admins keep the legacy event (NIK is theirs to
    /// see), and with Presence:ClientIdOnly=false (rollback) nobody leaves. Returns true when left.
    [HubMethodName(RealtimeEvents.PresenceIdOnlyMethod)]
    public async Task<bool> PresenceIdOnly()
    {
        var leave = PresenceLegacyPolicy.MayOptOut(config, IsAdmin);
        log.LogDebug("presence-legacy opt-out: {Leave}", leave);
        if (!leave) return false;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, RealtimeEvents.PresenceLegacyGroup);
        return true;
    }

    private bool IsAdmin => Context.User?.IsInRole("Admin") == true;

    private bool HasIdOnlyMarker() =>
        Context.GetHttpContext()?.Request.Query[PresenceLegacyPolicy.QueryKey].ToString() == "1";

    /// The last tab closing starts the offline grace period (see PresenceConnections).
    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var nik = Context.User?.FindFirst("nik")?.Value;
        if (!string.IsNullOrEmpty(nik)) connections.Disconnected(nik);
        await base.OnDisconnectedAsync(exception);
    }
}

public sealed class HubRealtime(IHubContext<AppHub> hub, IHubContext<IPop.Api.Notifications.NotificationHub> notif) : IRealtime
{
    /// The iPop Notifier listens on /hubs/notification only; the bell refresh goes there too.
    private Task Mirror(string evt, Func<IHubClients, IClientProxy> target, object? payload, CancellationToken ct) =>
        evt == RealtimeEvents.NotificationsChanged ? Send(target(notif.Clients), evt, payload, ct) : Task.CompletedTask;

    public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) =>
        Send(hub.Clients.All, evt, payload, ct);

    public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) =>
        Task.WhenAll(Send(hub.Clients.Group(RealtimeEvents.UserGroup(nik)), evt, payload, ct),
            Mirror(evt, c => c.Group(RealtimeEvents.UserGroup(nik)), payload, ct));

    public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default)
    {
        var groups = niks.Distinct().Select(RealtimeEvents.UserGroup).ToList();
        return Task.WhenAll(Send(hub.Clients.Groups(groups), evt, payload, ct), Mirror(evt, c => c.Groups(groups), payload, ct));
    }

    public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) =>
        Send(hub.Clients.Group(group), evt, payload, ct);

    /// Payload-less events go out with no arguments (the existing zero-arg client handlers);
    /// RealtimeArgs spreads into positional arguments.
    internal static object?[] Args(object? payload) => payload switch
    {
        null => [],
        RealtimeArgs a => a.Values,
        _ => [payload],
    };

    private static Task Send(IClientProxy target, string evt, object? payload, CancellationToken ct) =>
        target.SendCoreAsync(evt, Args(payload), ct);
}
