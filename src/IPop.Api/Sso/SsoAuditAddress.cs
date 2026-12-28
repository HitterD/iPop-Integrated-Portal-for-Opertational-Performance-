using System.Net;
using IPop.Api.Notifier;

namespace IPop.Api.Sso;

/// The address written to the audit columns of /connect/token (auth.login, auth.login_failed, auth.locked and the
/// short-lived session row). A registered app server listed in Sso:AuditForwardedFor:Peers (iDesk, 192.168.2.136)
/// forwards the person's address in X-Forwarded-For; only the entry that app wrote is used, and only here.
/// RemoteIpAddress, ClientAddress and every rate limiter keep the caller's own address, and Notifier:TrustedProxies is
/// not involved, so a host that is not listed gains nothing and a listed one cannot dodge a limiter.
public static class SsoAuditAddress
{
    private const int MaxHeader = 512;

    public static string? Of(HttpContext http, IConfiguration cfg)
    {
        var caller = ClientAddress.Of(http, cfg);
        if (caller is null || !IPAddress.TryParse(caller, out var callerIp)) return caller;
        var peers = cfg.GetSection("Sso:AuditForwardedFor:Peers").Get<string[]>() ?? [];
        if (!peers.Any(p => IPAddress.TryParse(p.Trim(), out var a) && Norm(a).Equals(Norm(callerIp)))) return caller;

        var header = http.Request.Headers["X-Forwarded-For"].ToString();
        if (header.Length is 0 or > MaxHeader) return caller;
        var chain = header.Split(',', StringSplitOptions.TrimEntries);

        // Right to left: our own proxies' hops, then the hop they saw (the app server itself), then what the app wrote.
        var i = chain.Length - 1;
        while (i >= 0 && IPAddress.TryParse(chain[i], out var hop) && ClientAddress.IsTrustedProxy(hop, cfg)) i--;
        if (i >= 0 && IPAddress.TryParse(chain[i], out var seen) && Norm(seen).Equals(Norm(callerIp))) i--;
        return i >= 0 && IPAddress.TryParse(chain[i], out var person) ? Norm(person).ToString() : caller;
    }

    private static IPAddress Norm(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
}
