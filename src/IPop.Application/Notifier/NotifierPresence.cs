using System.Net;

namespace IPop.Application.Notifier;

/// What the Notifier reports about one PC that is online (the heartbeat's server-seen address and its own LAN IPs).
public readonly record struct NotifierPc(string? RemoteIp, string? LocalIps);

/// Is a browser on the same PC as a running Notifier? Then iPop's own toast there would be the same thing twice
/// (BIGIS 71). Not "any Windows browser of this user" (the old rule paused the user's other Windows PCs too): the
/// browser registers its address (<c>PushSubscription.ClientIp</c>, refreshed on every page load) and the Notifier
/// reports the PC's. Anything unknown counts as "same PC", so the rule can only err towards no double.
public static class NotifierPresence
{
    /// First Notifier that shows the 08:00/13:00 summary itself (agreed with the Notifier, 2026-12-28). Older ones ignore it, so
    /// their PCs keep getting it from the browser.
    public static readonly Version ShowsDigestFrom = new(1, 10, 0);

    /// The version is the one the app reports with its heartbeat; missing or unreadable = an old one.
    public static bool ShowsDigest(string? appVersion) => Version.TryParse(appVersion, out var v) && v >= ShowsDigestFrom;

    /// Browser labels end with the OS ("Chrome · Windows"), see PushEndpoints.DeviceLabel.
    public static bool IsWindowsBrowser(string? label) => label is not null && label.EndsWith("· Windows", StringComparison.Ordinal);

    /// The browser's address is the PC's address (as the server saw it) or one of the PC's own LAN IPs. A missing
    /// address on either side can't tell the PCs apart, so it matches, except with <paramref name="unknownIsSame"/> false.
    public static bool IsSamePc(string? browserIp, NotifierPc pc, bool unknownIsSame = true)
    {
        if (Normalize(browserIp) is not { } b) return unknownIsSame;
        var remote = Normalize(pc.RemoteIp);
        var locals = (pc.LocalIps ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries).Select(Normalize).OfType<string>().ToList();
        if (remote is null && locals.Count == 0) return unknownIsSame;
        return b == remote || locals.Contains(b);
    }

    /// True when this Windows browser's toast is already shown by a Notifier on the same PC.
    public static bool CoversBrowser(string? label, string? browserIp, IEnumerable<NotifierPc> onlinePcs, bool unknownIsSame = true) =>
        IsWindowsBrowser(label) && onlinePcs.Any(pc => IsSamePc(browserIp, pc, unknownIsSame));

    /// The same for the 08:00/13:00 summary, given only the PCs whose app shows it. An unknown address is not the same PC here:
    /// the summary comes twice a day, so missing it is worse than seeing it twice.
    public static bool CoversDigest(string? label, string? browserIp, IEnumerable<NotifierPc> showingPcs) =>
        CoversBrowser(label, browserIp, showingPcs, unknownIsSame: false);

    private static string? Normalize(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip.Trim(), out var a)) return null;
        return (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToString();
    }
}
