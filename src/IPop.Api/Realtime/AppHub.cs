using IPop.Api.Presence;
using IPop.Application.Realtime;
using Microsoft.AspNetCore.SignalR;

namespace IPop.Api.Realtime;

/// The single hub (/hubs/app). Every connection joins its user group so IRealtime.ToUserAsync
/// reaches all of that user's tabs; conversation groups are joined by module hub methods.
public class AppHub(PresenceConnections connections) : Hub
{
    public override async Task OnConnectedAsync()
    {
        // Joined before the client can call anything: a new or old client gets the legacy presence event
        // until it opts out with PresenceIdOnly (item 230 step C).
        await Groups.AddToGroupAsync(Context.ConnectionId, RealtimeEvents.PresenceLegacyGroup);
        var nik = Context.User?.FindFirst("nik")?.Value;
        if (!string.IsNullOrEmpty(nik))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, RealtimeEvents.UserGroup(nik));
            connections.Connected(nik);
        }
        await base.OnConnectedAsync();
    }

    /// Item 230 step C: the caller's presence consumers all read presenceChangedById, so this connection
    /// stops receiving presenceChanged(nik, ..). Per connection: a reconnect joins the legacy group again and
    /// the client calls this again. Admins keep the legacy event (NIK is theirs to see). Returns true when left.
    [HubMethodName(RealtimeEvents.PresenceIdOnlyMethod)]
    public async Task<bool> PresenceIdOnly()
    {
        if (Context.User?.IsInRole("Admin") == true) return false;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, RealtimeEvents.PresenceLegacyGroup);
        return true;
    }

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
