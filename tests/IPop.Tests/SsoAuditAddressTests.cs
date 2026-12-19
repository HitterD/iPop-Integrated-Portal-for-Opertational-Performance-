using System.Net;
using IPop.Api.Notifier;
using IPop.Api.Sso;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPop.Tests;

/// Item 319, option B: iDesk (192.168.2.136) sends the person's address in X-Forwarded-For on /connect/token. It is
/// used for the audit columns of that path only; RemoteIpAddress, ClientAddress and every limiter keep the peer.
public class SsoAuditAddressTests
{
    private static IConfiguration Cfg(bool idesk = true)
    {
        var d = new Dictionary<string, string?>
        {
            ["Notifier:TrustedProxies:0"] = "10.42.0.0/16", ["Notifier:TrustedProxies:1"] = "192.168.2.2", ["Notifier:TrustedProxies:2"] = "192.168.2.3",
        };
        if (idesk) d["Sso:AuditForwardedFor:Peers:0"] = "192.168.2.136";
        return new ConfigurationBuilder().AddInMemoryCollection(d).Build();
    }

    private static HttpContext Via(string peer, string? xff)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        if (xff is not null) http.Request.Headers["X-Forwarded-For"] = xff;
        return http;
    }

    [Fact]
    public void iDesk_through_the_ingress_audits_the_PC_and_the_limiter_key_stays_iDesk()
    {
        // iDesk writes <PC>, Zoraxy appends iDesk, Traefik appends Zoraxy; the pod sees Traefik in 10.42/16.
        var http = Via("10.42.1.7", "10.12.12.67, 192.168.2.136, 192.168.2.2");
        Assert.Equal("10.12.12.67", SsoAuditAddress.Of(http, Cfg()));
        Assert.Equal("192.168.2.136", ClientAddress.Of(http, Cfg()));          // what limiters and RemoteIpAddress use
        Assert.Equal(IPAddress.Parse("10.42.1.7"), http.Connection.RemoteIpAddress);
    }

    [Fact]
    public void iDesk_calling_directly_audits_the_PC()
        => Assert.Equal("10.12.12.67", SsoAuditAddress.Of(Via("192.168.2.136", "10.12.12.67"), Cfg()));

    [Fact]
    public void A_spoofed_left_entry_is_ignored_only_the_entry_iDesk_wrote_counts()
        => Assert.Equal("10.12.12.67", SsoAuditAddress.Of(Via("10.42.1.7", "1.2.3.4, 10.12.12.67, 192.168.2.136, 192.168.2.2"), Cfg()));

    [Theory]
    [InlineData("10.42.1.7", "10.12.12.67, 192.168.2.137, 192.168.2.2")]   // another LAN host through the ingress
    [InlineData("192.168.2.137", "10.12.12.67")]                           // another host directly
    public void Any_other_caller_keeps_its_own_address(string peer, string xff)
    {
        var http = Via(peer, xff);
        Assert.Equal(ClientAddress.Of(http, Cfg()), SsoAuditAddress.Of(http, Cfg()));
    }

    [Theory]
    [InlineData("not-an-ip, 192.168.2.136, 192.168.2.2")]
    [InlineData("192.168.2.136, 192.168.2.2")]          // iDesk sent nothing yet
    [InlineData("")]
    public void Missing_or_invalid_forwarded_entry_falls_back_to_the_caller(string xff)
        => Assert.Equal("192.168.2.136", SsoAuditAddress.Of(Via("10.42.1.7", xff + (xff.Length == 0 ? "192.168.2.136, 192.168.2.2" : "")), Cfg()));

    [Fact]
    public void Oversized_header_and_unconfigured_peers_are_not_believed()
    {
        var big = string.Join(", ", Enumerable.Repeat("10.12.12.67", 200)) + ", 192.168.2.136, 192.168.2.2";
        Assert.Equal("192.168.2.136", SsoAuditAddress.Of(Via("10.42.1.7", big), Cfg()));
        Assert.Equal("192.168.2.136", SsoAuditAddress.Of(Via("10.42.1.7", "10.12.12.67, 192.168.2.136, 192.168.2.2"), Cfg(idesk: false)));
    }

    [Fact]
    public void The_cluster_config_lists_iDesk_for_audit_and_leaves_TrustedProxies_alone()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "IPop.slnx"))) d = d.Parent;
        var lines = File.ReadAllLines(Path.Combine(d!.FullName, "deploy", "k8s", "apps", "ipop-base", "config.yaml")).Select(l => l.Trim()).ToArray();
        Assert.Contains("Sso__AuditForwardedFor__Peers__0: \"192.168.2.136\"", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("Notifier__TrustedProxies__") && l.Contains("192.168.2.136"));
    }
}
