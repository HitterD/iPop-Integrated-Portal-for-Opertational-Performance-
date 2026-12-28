using Bunit;
using IPop.Application.Files;
using IPop.Web.Components.Files;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Xunit;

namespace IPop.Tests.NasConnect;

/// BIGIS #55 approved mockup: each site's state, cause and action; the dialog skips sites where a password
/// can't help; Contact ICT carries the details but never a password.
public class NasSiteViewTests
{
    private static SiteStatusDto St(string state, string? user = "dimas") => new("krw", state, user, "m", null);
    private static readonly CredentialStatusDto Row = new(true, false, "dimas", "krw");

    [Theory]
    [InlineData(SiteStates.Connected, "ok")]
    [InlineData(SiteStates.NeedsLogin, "wrong")]
    [InlineData(SiteStates.Blocked, "blocked")]
    [InlineData(SiteStates.Held, "held")]
    [InlineData(SiteStates.PasswordExpired, "expired")]
    [InlineData(SiteStates.OtpRequired, "otp")]
    [InlineData(SiteStates.Slow, "timeout")]
    [InlineData(SiteStates.NotSignedIn, "none")]
    [InlineData(SiteStates.Error, "error")]
    public void Live_status_maps_to_a_view(string state, string key) => Assert.Equal(key, NasSiteView.KeyFor(St(state), Row, false));

    [Fact]
    public void A_stored_row_alone_is_checking_never_signed_in()
    {
        Assert.Equal("checking", NasSiteView.KeyFor(null, Row, false));
        Assert.Equal("checking", NasSiteView.KeyFor(St(SiteStates.Unchecked), Row, false));
        Assert.Equal("wrong", NasSiteView.KeyFor(null, Row with { IsInvalid = true }, false));
        Assert.Equal("none", NasSiteView.KeyFor(null, null, false));
        Assert.Equal("checking", NasSiteView.KeyFor(St(SiteStates.Connected), Row, true));
    }

    [Fact]
    public void Only_password_fixable_sites_are_signed_in_by_all_sites()
    {
        var signable = new[] { "ok", "checking", "wrong", "blocked", "held", "expired", "otp", "timeout", "none", "error" }
            .Where(k => NasSiteView.For(k, "X", null).CanSignIn).ToArray();
        Assert.Equal(["wrong", "expired", "none", "error"], signable);
        Assert.Equal("Contact ICT", NasSiteView.For("blocked", "SPJ", null).Action);
        Assert.Equal("ict", NasSiteView.For("otp", "SPJ", null).ActionKind);
        Assert.Equal("retry", NasSiteView.For("timeout", "KRW", null).ActionKind);
    }

    [Fact]
    public void Ict_ticket_has_site_nas_status_and_time_but_no_secret()
    {
        var since = new DateTime(2026, 12, 11, 8, 44, 0, DateTimeKind.Utc);
        var (title, body) = NasSiteView.For("blocked", "SPJ", "dimas.pratama").IctTicket("SPJ", "SJA Sepanjang", "192.168.2.16", since, DateTime.UtcNow);

        Assert.Equal("Files: SPJ NAS - Blocked by this NAS", title);
        Assert.Contains("Site: SPJ (SJA Sepanjang)", body);
        Assert.Contains("NAS: 192.168.2.16", body);
        Assert.Contains("Status: Blocked by this NAS (blocked)", body);
        Assert.Contains($"Since: {since.ToLocalTime():dd MMM yyyy HH:mm}", body);
        Assert.DoesNotContain("dimas", body + title);              // no account name
        Assert.DoesNotContain("password:", body.ToLowerInvariant());
    }

    [Fact]
    public void Summary_and_result_name_the_sites()
    {
        var sites = new List<(string, NasSiteView)>
        {
            ("SPJ", NasSiteView.For("blocked", "SPJ", null)), ("KRW", NasSiteView.For("timeout", "KRW", null)),
            ("JTB", NasSiteView.For("ok", "JTB", "d")), ("SMG", NasSiteView.For("wrong", "SMG", null)),
        };
        Assert.Equal(("err", "3 of 4 sites need you: SPJ blocked · KRW not answering · SMG wrong password."), NasSiteView.Summary(sites, "d"));

        var r = NasSiteView.Result(["SMG"], [sites[0], sites[1]], 4, "d");
        Assert.Equal("Signed in on SMG. Still not working:", r.Lead);
        Assert.Equal(["SPJ: blocked (contact ICT)", "KRW: not answering (try again)"], r.Items);
        Assert.Equal("Signed in on all 4 sites as d.", NasSiteView.Result(["SPJ", "KRW", "JTB", "SMG"], [], 4, "d").Lead);
    }

    private static IReadOnlyList<NasSignInPanel.Site> Mixed() =>
    [
        new("spj", "SPJ", NasSiteView.For("blocked", "SPJ", null)), new("krw", "KRW", NasSiteView.For("timeout", "KRW", null)),
        new("jtb", "JTB", NasSiteView.For("ok", "JTB", "d")), new("smg", "SMG", NasSiteView.For("wrong", "SMG", null)),
    ];

    [Fact]
    public void Dialog_all_sites_lists_each_cause_skips_blocked_and_hints_the_format()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose; // the password field draws its eye icon
        var cut = ctx.Render<NasSignInPanel>(p => p.Add(x => x.Sites, Mixed()).Add(x => x.Title, "Connect to all sites"));

        Assert.Equal(4, cut.FindAll(".files-site-row").Count);
        Assert.Contains("Blocked by this NAS", cut.Markup);
        Assert.Contains("Sign in again on SMG", cut.Markup);
        Assert.Contains("SPJ is skipped (blocked)", cut.Markup);
        Assert.Contains("KRW is skipped (not answering)", cut.Markup);
        Assert.Contains("name@domain", cut.Markup);
        Assert.DoesNotContain("alice", cut.Markup);
        Assert.Contains("Sign in on all sites", cut.Find(".nas-cred-foot .btn").TextContent);
    }

    [Fact]
    public void Dialog_for_a_blocked_site_offers_contact_ict_not_a_password_box()
    {
        using var ctx = new BunitContext();
        (string, string)? act = null;
        var cut = ctx.Render<NasSignInPanel>(p => p.Add(x => x.Sites, Mixed()).Add(x => x.Selected, "spj")
            .Add(x => x.OnAction, EventCallback.Factory.Create<(string Kind, string Site)>(this, a => act = a)));

        Assert.Empty(cut.FindAll("input[type=password]"));
        Assert.Contains("won't work until ICT unblocks", cut.Markup);
        cut.Find(".nas-cred-foot .btn").Click();
        Assert.Equal(("ict", "spj"), act);
    }

    [Fact]
    public void Centre_names_the_cause_and_its_actions()
    {
        using var ctx = new BunitContext();
        var acts = new List<string>();
        var cut = ctx.Render<NasSiteEmpty>(p => p.Add(x => x.View, NasSiteView.For("timeout", "KRW", null)).Add(x => x.Site, "KRW")
            .Add(x => x.OtherSite, "JTB").Add(x => x.OnAction, EventCallback.Factory.Create<string>(this, a => acts.Add(a))));

        Assert.Contains("KRW isn't answering", cut.Markup);
        Assert.Contains("Open JTB", cut.Markup);
        for (var i = 0; i < cut.FindAll("button").Count; i++) cut.FindAll("button")[i].Click();
        Assert.Equal(["retry", "other"], acts);

        var blocked = ctx.Render<NasSiteEmpty>(p => p.Add(x => x.View, NasSiteView.For("blocked", "SPJ", null)).Add(x => x.Site, "SPJ"));
        Assert.Contains("Contact ICT", blocked.Markup);
        Assert.Contains("Copy details", blocked.Markup);
        Assert.DoesNotContain("Sign in", blocked.Markup);
    }
}
