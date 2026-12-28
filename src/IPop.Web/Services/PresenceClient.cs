using IPop.Application.Realtime;
using Microsoft.AspNetCore.SignalR.Client;

namespace IPop.Web.Services;

/// Item 261 (NIK step D): this tab reads presence by user id only, so it asks the server to leave it out of the
/// legacy presenceChanged(nik, status) broadcast. Every Web consumer (ChatState, Directory, Dashboard,
/// EmployeeProfile, NewChatPanel, MainLayout) reads AuthState.PresenceChangedById.
public static class PresenceClient
{
    /// Used when the server's answer is missing (older API, network): id-only, the owner's rule for non-admins.
    public const bool DefaultIdOnly = true;

    /// Query marker on the /hubs/app URL: the server never puts a marked connection in the legacy group,
    /// so there is no window between connect and the PresenceIdOnly call.
    public const string QueryMarker = "idOnly=1";

    private static bool loggedFailure;

    /// The server's switch (Presence:ClientIdOnly, GET /api/presence/config) so a rollback needs no Web rebuild.
    /// Bounded: a slow API must not hold up the hub, so after 3 s the default applies.
    public static async Task<bool> LoadIdOnlyAsync(AuthState auth)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var r = await auth.GetResultAsync<PresenceConfigDto>("/api/presence/config", cts.Token);
            return r.IsOk && r.Value is { } cfg ? cfg.IdOnly : DefaultIdOnly;
        }
        catch { return DefaultIdOnly; }
    }

    public static Uri HubUrl(Uri hubUrl, bool idOnly) =>
        idOnly ? new UriBuilder(hubUrl) { Query = QueryMarker }.Uri : hubUrl;

    /// Backup for the query marker, called after every (re)connect. Admins get false and keep the legacy event.
    public static async Task OptOutAsync(HubConnection hub, bool idOnly)
    {
        if (!idOnly || hub.State != HubConnectionState.Connected) return;
        try { await hub.InvokeAsync<bool>(RealtimeEvents.PresenceIdOnlyMethod); }
        catch (Exception ex) { LogFailureOnce(ex); }
    }

    /// One console line per tab, type name only: no NIK, token or URL in the log.
    private static void LogFailureOnce(Exception ex)
    {
        if (loggedFailure) return;
        loggedFailure = true;
        Console.WriteLine($"[presence] id-only opt-out failed ({ex.GetType().Name}); the query marker still applies");
    }
}

public sealed record PresenceConfigDto(bool IdOnly);
