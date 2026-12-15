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

        // The browser's address = the right-most forwarded hop that is not itself a trusted proxy. A proxy that adds
        // its own peer to the chain (Traefik appends Zoraxy: "browser, 192.168.2.2") or fills X-Real-IP with the address
        // it saw (Traefik when Zoraxy sent none) must not become "the client". NPM's X-Real-IP is the browser itself.
        // X-Real-IP first (what NPM/Zoraxy report), then the X-Forwarded-For chain from the right.
        var candidates = new List<IPAddress>();
        if (IPAddress.TryParse(http.Request.Headers["X-Real-IP"].ToString().Trim(), out var real)) candidates.Add(Normalize(real));
        var chain = http.Request.Headers["X-Forwarded-For"].ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(h => IPAddress.TryParse(h, out var ip) ? Normalize(ip) : null).OfType<IPAddress>();
        candidates.AddRange(chain.Reverse());
        foreach (var hop in candidates)
            if (!proxies.Any(x => IsProxy(x, hop))) return hop.ToString();
        return peer.ToString();
    }

    private static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    private static bool IsProxy(string entry, IPAddress peer) =>
        entry.Contains('/')
            ? System.Net.IPNetwork.TryParse(entry, out var net) && net.Contains(peer)
            : IPAddress.TryParse(entry, out var a) && a.Equals(peer);
}
