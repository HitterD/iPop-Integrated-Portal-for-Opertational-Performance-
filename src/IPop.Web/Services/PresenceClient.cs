using IPop.Application.Realtime;
using Microsoft.AspNetCore.SignalR.Client;

namespace IPop.Web.Services;

/// Item 230 step C: opt this tab out of the legacy presenceChanged(nik, status) broadcast.
public static class PresenceClient
{
    /// Flip to true only when NO Web consumer reads AuthState.PresenceChanged (nik) any more:
    /// ChatState, Directory, Dashboard, EmployeeProfile, NewChatPanel and MainLayout must all read
    /// PresenceChangedById first. While false the server keeps sending this tab the legacy event, as before.
    public const bool IdOnly = false;

    /// Called after every (re)connect: the server puts each new connection back in the legacy group.
    public static Task OptOutAsync(HubConnection hub) => OptOutAsync(hub, IdOnly);

    public static async Task OptOutAsync(HubConnection hub, bool idOnly)
    {
        if (!idOnly || hub.State != HubConnectionState.Connected) return;
        try { await hub.InvokeAsync<bool>(RealtimeEvents.PresenceIdOnlyMethod); }
        catch { /* an older server has no such method: the tab simply keeps the legacy event */ }
    }
}
