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

    /// First Notifier that says when it is sounding a meeting ring (kontrak-dering-dobel.md).
    public static readonly Version TellsRingSoundFrom = new(1, 10, 3);
    public static bool TellsRingSound(string? appVersion) => Version.TryParse(appVersion, out var v) && v >= TellsRingSoundFrom;

    /// The Notifier on the browser's own PC, for sound: only when it is certain, or nobody would ring. The address must be a known
    /// one of the local network and fit exactly one of the PCs (<paramref name="onlinePcs"/>: all of them, whatever the version).
    /// That PC must also own the address: one the server sees but the PC does not have is a gateway's, with other PCs behind it.
    public static int? CertainPc(string? label, string? browserIp, IReadOnlyList<NotifierPc> onlinePcs)
    {
        if (!IsWindowsBrowser(label) || !IsLocal(browserIp)) return null;
        var fits = Enumerable.Range(0, onlinePcs.Count).Where(i => IsSamePc(browserIp, onlinePcs[i], unknownIsSame: false)).Take(2).ToList();
        return fits.Count == 1 && Normalize(browserIp) is var b && Normalize(onlinePcs[fits[0]].RemoteIp) == b
            && Addresses(onlinePcs[fits[0]].LocalIps).Contains(b) ? fits[0] : null;
    }

    /// 10/8, 172.16/12, 192.168/16. Behind a public address there can be several PCs.
    private static bool IsLocal(string? ip) => Normalize(ip) is { } n && IPAddress.Parse(n).GetAddressBytes() is { Length: 4 } b
        && (b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and < 32) || (b[0] == 192 && b[1] == 168));

    /// Browser labels end with the OS ("Chrome · Windows"), see PushEndpoints.DeviceLabel.
    public static bool IsWindowsBrowser(string? label) => label is not null && label.EndsWith("· Windows", StringComparison.Ordinal);

    /// The browser's address is the PC's address (as the server saw it) or one of the PC's own LAN IPs. A missing
    /// address on either side can't tell the PCs apart, so it matches, except with <paramref name="unknownIsSame"/> false.
    public static bool IsSamePc(string? browserIp, NotifierPc pc, bool unknownIsSame = true)
    {
        if (Normalize(browserIp) is not { } b) return unknownIsSame;
        var remote = Normalize(pc.RemoteIp);
        var locals = Addresses(pc.LocalIps);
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

    private static List<string> Addresses(string? ips) =>
        (ips ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries).Select(Normalize).OfType<string>().ToList();

    private static string? Normalize(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip.Trim(), out var a)) return null;
        return (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToString();
    }
}
