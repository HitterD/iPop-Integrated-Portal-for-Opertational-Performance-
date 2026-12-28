using System.Net;

namespace IPop.Api.Notifier;

/// The PC's own address, not the reverse proxy's: in production every request reaches the API from NPM
/// (192.168.2.3), so "same address as the browser" would match the whole company. Forwarded headers are believed
/// only when the request comes straight from a trusted proxy (Notifier:TrustedProxies, default NPM + this host).
/// Entries are addresses or CIDR ranges (in the cluster the ingress pods live in the pod network, e.g. 10.42.0.0/16).
public static class ClientAddress
{
    private static readonly string[] DefaultProxies = ["192.168.2.3", "127.0.0.1", "::1"];

    public static string? Of(HttpContext http, IConfiguration cfg)
    {
        var peer = http.Connection.RemoteIpAddress;
        if (peer is null) return null;
        if (peer.IsIPv4MappedToIPv6) peer = peer.MapToIPv4();
        var proxies = cfg.GetSection("Notifier:TrustedProxies").Get<string[]>() is { Length: > 0 } p ? p : DefaultProxies;
        if (!proxies.Any(x => IsProxy(x, peer))) return peer.ToString();

        // The browser's address = the right-most X-Forwarded-For hop that is not itself a trusted proxy: every proxy on
        // the way appends what it saw, so the hops to the right of that one are ours and the one itself was seen by
        // our own proxy; whatever the client wrote to the left cannot reach it. X-Real-IP is a single header a client can
        // send too (a proxy that does not overwrite it passes it on), so it is only believed when there is no chain at
        // all (NPM style) and never when it contradicts the chain. A proxy's own address ("browser, 192.168.2.2" from
        // Traefik, or X-Real-IP set to Zoraxy) is never "the client". Nothing usable = the proxy's peer.
        var chain = http.Request.Headers["X-Forwarded-For"].ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(h => IPAddress.TryParse(h, out var ip) ? Normalize(ip) : null).OfType<IPAddress>().ToList();
        if (chain.Count > 0)
        {
            for (var i = chain.Count - 1; i >= 0; i--)
                if (!proxies.Any(x => IsProxy(x, chain[i]))) return chain[i].ToString();
            return peer.ToString();
        }
        if (IPAddress.TryParse(http.Request.Headers["X-Real-IP"].ToString().Trim(), out var real) && Normalize(real) is var r
            && !proxies.Any(x => IsProxy(x, r))) return r.ToString();
        return peer.ToString();
    }

    /// One of Notifier:TrustedProxies (default NPM + this host); for SsoAuditAddress, which walks the same chain.
    public static bool IsTrustedProxy(IPAddress ip, IConfiguration cfg)
    {
        var proxies = cfg.GetSection("Notifier:TrustedProxies").Get<string[]>() is { Length: > 0 } p ? p : DefaultProxies;
        var n = Normalize(ip);
        return proxies.Any(x => IsProxy(x, n));
    }

    private static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    private static bool IsProxy(string entry, IPAddress peer) =>
        entry.Contains('/')
            ? System.Net.IPNetwork.TryParse(entry, out var net) && net.Contains(peer)
            : IPAddress.TryParse(entry, out var a) && a.Equals(peer);
}
