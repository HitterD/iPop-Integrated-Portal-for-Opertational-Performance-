using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using IPop.Infrastructure.Files;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPop.Tests;

/// NAS TLS trust: pinned hosts accept only their own key (even with an invalid chain), unpinned hosts need a valid
/// chain, and every configured NAS server has a pin (otherwise that NAS would stop working).
public class NasCertificatePinTests
{
    private static X509Certificate2 SelfSigned(string cn)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest($"CN={cn}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    private static NasCertificatePins Pins(params (string Host, string Pin)[] pins) => new(new ConfigurationBuilder()
        .AddInMemoryCollection(pins.Select(p => new KeyValuePair<string, string?>($"Synology:CertificatePins:{p.Host}", p.Pin))).Build());

    [Fact]
    public void Pinned_host_accepts_its_key_despite_chain_errors_and_refuses_any_other()
    {
        using var nas = SelfSigned("synology"); using var attacker = SelfSigned("synology");
        var pins = Pins(("10.12.2.6", NasCertificatePins.PinOf(nas)));
        Assert.True(pins.Accept("10.12.2.6", nas, SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.False(pins.Accept("10.12.2.6", attacker, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(pins.Accept("10.12.2.6", attacker, SslPolicyErrors.None));   // pinned = the pin decides
    }

    [Fact]
    public void Unknown_host_name_ip_targets_accepts_any_configured_nas_key_only()
    {
        using var nas = SelfSigned("synology"); using var attacker = SelfSigned("synology");
        var pins = Pins(("10.12.2.6", NasCertificatePins.PinOf(nas)));
        Assert.True(pins.Accept("", nas, SslPolicyErrors.RemoteCertificateChainErrors));       // TargetHostName empty for IPs
        Assert.False(pins.Accept("", attacker, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void The_set_of_all_pins_is_built_once_not_per_handshake()
    {
        // B9 (BIGIS #55): it was a property returning a new Lazy, rebuilt on every TLS handshake without SNI.
        var field = typeof(NasCertificatePins).GetField("_all", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(field);
        Assert.True(field!.IsInitOnly);
        Assert.Null(typeof(NasCertificatePins).GetProperty("_all", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance));
        using var nas = SelfSigned("synology");
        var pins = Pins(("10.12.2.6", NasCertificatePins.PinOf(nas)), ("10.14.2.16", "other"));
        Assert.Same(field.GetValue(pins), field.GetValue(pins));
        Assert.Equal(2, ((HashSet<string>)field.GetValue(pins)!).Count);
    }

    [Fact]
    public void Unpinned_host_needs_a_valid_chain()
    {
        using var c = SelfSigned("other");
        var pins = Pins();
        Assert.False(pins.Accept("10.99.0.1", c, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.True(pins.Accept("10.99.0.1", c, SslPolicyErrors.None));
    }

    [Fact]
    public void Env_var_style_host_keys_are_understood()
    {
        using var c = SelfSigned("synology");
        Assert.True(Pins(("10_14_2_16", NasCertificatePins.PinOf(c))).Accept("10.14.2.16", c, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void Every_configured_nas_has_a_pin()
    {
        var api = Path.Combine(NotifierLinkTests.RepoRoot(), "src", "IPop.Api");
        var cfg = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(api, "appsettings.json"))
            .AddJsonFile(Path.Combine(api, "appsettings.Development.json"), optional: true)
            .Build();
        var pinned = cfg.GetSection("Synology:CertificatePins").GetChildren().Select(c => c.Key).ToHashSet();
        var hosts = cfg.GetSection("Synology:Servers").GetChildren().Select(s => new Uri(s.Value!).Host).ToList();
        Assert.NotEmpty(hosts);
        Assert.All(hosts, h => Assert.Contains(h, pinned));
    }
}

public class SynologySessionCacheTests
{
    [Fact]
    public void An_unreachable_nas_is_skipped_for_30_seconds_then_tried_again()
    {
        var cache = new SynologySessionCache();
        var t0 = new DateTime(2026, 11, 5, 3, 0, 0, DateTimeKind.Utc);
        Assert.False(cache.IsUnreachable("krw", t0));
        cache.MarkUnreachable("krw", t0);
        Assert.True(cache.IsUnreachable("KRW", t0.AddSeconds(10)));
        Assert.False(cache.IsUnreachable("spj", t0.AddSeconds(10)));
        Assert.False(cache.IsUnreachable("krw", t0.AddSeconds(31)));
        cache.MarkUnreachable("krw", t0);
        cache.MarkReachable("krw");
        Assert.False(cache.IsUnreachable("krw", t0.AddSeconds(1)));
    }
}
