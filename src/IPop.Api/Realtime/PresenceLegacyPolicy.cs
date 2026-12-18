namespace IPop.Api.Realtime;

/// Item 261 (NIK step D): who gets the legacy presenceChanged(nik, status) broadcast. NIK is for admins only, so by
/// default a non-admin connection never joins the legacy group; everyone reads presenceChangedById.
///
/// Server switches (environment Presence__ClientIdOnly / Presence__LegacyForUnmarkedClients, no rebuild):
/// - Presence:ClientIdOnly (default true). false = rollback: every connection joins the legacy group, the ?idOnly=1
///   marker and PresenceIdOnly are ignored, and GET /api/presence/config tells tabs not to opt out.
/// - Presence:LegacyForUnmarkedClients (default false). true = transition: a non-admin tab without the marker (an
///   old build that has not reloaded) still joins, so its NIK-keyed presence keeps updating.
public static class PresenceLegacyPolicy
{
    public const string ClientIdOnlyKey = "Presence:ClientIdOnly";
    public const string LegacyForUnmarkedKey = "Presence:LegacyForUnmarkedClients";
    public const string QueryKey = "idOnly";

    public readonly record struct Decision(bool Join, string Reason);

    public static bool ClientIdOnly(IConfiguration config) => config.GetValue(ClientIdOnlyKey, true);

    public static Decision OnConnect(IConfiguration config, bool isAdmin, bool marked)
    {
        if (isAdmin) return new(true, "admin");
        if (!ClientIdOnly(config)) return new(true, "rollback");
        if (marked) return new(false, "marked");
        return config.GetValue(LegacyForUnmarkedKey, false) ? new(true, "unmarked-transition") : new(false, "unmarked");
    }

    public static bool MayOptOut(IConfiguration config, bool isAdmin) => !isAdmin && ClientIdOnly(config);
}
