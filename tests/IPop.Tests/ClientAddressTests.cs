using System.Net;
using IPop.Api.Notifier;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPop.Tests;

public class ClientAddressTests
{
    private static HttpContext Request(string peer, string? realIp)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        if (realIp is not null) http.Request.Headers["X-Real-IP"] = realIp;
        return http;
    }

    private static IConfiguration Proxies(params string[] proxies) => new ConfigurationBuilder()
        .AddInMemoryCollection(proxies.Select((p, i) => new KeyValuePair<string, string?>($"Notifier:TrustedProxies:{i}", p)))
        .Build();

    [Fact]
    public void Proxy_in_a_trusted_cidr_range_passes_on_the_browser_address()
    {
        Assert.Equal("192.168.5.20", ClientAddress.Of(Request("10.42.1.7", "192.168.5.20"), Proxies("10.42.0.0/16")));
    }

    [Fact]
    public void Peer_outside_the_trusted_range_is_taken_as_is()
    {
        Assert.Equal("10.43.0.9", ClientAddress.Of(Request("10.43.0.9", "192.168.5.20"), Proxies("10.42.0.0/16")));
    }

    [Fact]
    public void Single_address_entries_still_work()
    {
        Assert.Equal("192.168.5.20", ClientAddress.Of(Request("192.168.2.2", "192.168.5.20"), Proxies("192.168.2.2")));
    }

    [Fact]
    public void Auth_endpoints_record_the_browser_address_not_the_proxy_behind_NPM()
    {
        // Production: every request reaches the API from NPM, so the raw peer is the same for the whole office.
        var cfg = Proxies("192.168.2.3");
        Assert.Equal("10.10.6.51", IPop.Api.Endpoints.AuthEndpoints.ClientIp(Request("192.168.2.3", "10.10.6.51"), cfg));
        Assert.Equal("10.10.6.77", IPop.Api.Endpoints.AuthEndpoints.ClientIp(Request("192.168.2.3", "10.10.6.77"), cfg));
        // A direct caller cannot spoof the header: only a trusted proxy's forwarded address is believed.
        Assert.Equal("203.0.113.9", IPop.Api.Endpoints.AuthEndpoints.ClientIp(Request("203.0.113.9", "10.10.6.51"), cfg));
    }

    private static HttpContext Chain(string peer, string? realIp, string? xff)
    {
        var http = Request(peer, realIp);
        if (xff is not null) http.Request.Headers["X-Forwarded-For"] = xff;
        return http;
    }

    [Fact]
    public void Zoraxy_then_Traefik_chain_gives_the_browser_not_the_proxy_hop()
    {
        // k3s: browser → Zoraxy (192.168.2.2) → Traefik (hostNetwork) → API pod. Traefik appends Zoraxy's address.
        var cfg = Proxies("10.42.0.0/16", "192.168.2.2", "192.168.2.3");
        Assert.Equal("10.10.6.51", ClientAddress.Of(Chain("10.42.1.1", null, "10.10.6.51, 192.168.2.2"), cfg));
        // Traefik fills X-Real-IP with the peer it saw (Zoraxy) when Zoraxy sent none: that is not the client.
        Assert.Equal("10.10.6.51", ClientAddress.Of(Chain("10.42.1.1", "192.168.2.2", "10.10.6.51, 192.168.2.2"), cfg));
        // Zoraxy sends X-Real-IP itself: believed.
        Assert.Equal("10.10.6.51", ClientAddress.Of(Chain("10.42.1.1", "10.10.6.51", "10.10.6.51, 192.168.2.2"), cfg));
    }

    [Fact]
    public void A_client_cannot_spoof_a_hop_past_the_trusted_proxies_and_all_proxy_chains_fall_back_to_the_peer()
    {
        var cfg = Proxies("10.42.0.0/16", "192.168.2.2");
        // Spoofed leftmost entry: the right-most non-proxy hop (what Zoraxy actually saw) wins.
        Assert.Equal("10.10.6.51", ClientAddress.Of(Chain("10.42.1.1", null, "1.2.3.4, 10.10.6.51, 192.168.2.2"), cfg));
        Assert.Equal("10.42.1.1", ClientAddress.Of(Chain("10.42.1.1", null, "192.168.2.2"), cfg));
        Assert.Equal("10.42.1.1", ClientAddress.Of(Request("10.42.1.1", null), cfg));
    }

    [Fact]
    public void A_client_sent_X_Real_IP_never_overrides_the_forwarded_chain()
    {
        // A proxy that does not overwrite X-Real-IP passes the client's own value on: the chain our proxies built wins.
        var cfg = Proxies("10.42.0.0/16", "192.168.2.2");
        Assert.Equal("10.10.6.51", ClientAddress.Of(Chain("10.42.1.1", "1.2.3.4", "10.10.6.51, 192.168.2.2"), cfg));
        Assert.Equal("10.10.6.51", ClientAddress.Of(Chain("10.42.1.1", "1.2.3.4", "10.10.6.51"), cfg));
        // Chain made only of proxies: the header is not believed either.
        Assert.Equal("10.42.1.1", ClientAddress.Of(Chain("10.42.1.1", "1.2.3.4", "192.168.2.2"), cfg));
        // A spoofed X-Real-IP that is itself a proxy address is ignored too.
        Assert.Equal("10.42.1.1", ClientAddress.Of(Request("10.42.1.1", "192.168.2.2"), cfg));
    }
}
