using IPop.Api.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPop.Tests;

/// Prod report 2026-12-17: the "Reset your IPop password" email arrived, but "Choose a new password" never let the
/// person set one. The token itself is fine (PasswordResetTests); these cover the link. Rendered behaviour of the guard
/// and the page: PasswordResetGuardTests.
public class PasswordResetLinkTests
{
    // A browser that still holds a session (the same PC, a phone that stayed signed in) restored it on the link and
    // the Router guard sent every auth page to /dashboard (or /set-password): the form never showed, and the
    // voluntary change on /settings needs the current password the person has forgotten.
    [Theory]
    [InlineData("reset-password", "?token=abc_DEF-123", true)]
    [InlineData("reset-password", "token=abc", true)]
    [InlineData("Reset-Password/", "?x=1&token=abc", true)]
    [InlineData("reset-password", "", false)]
    [InlineData("reset-password", "?token=", false)]
    [InlineData("forgot-password", "?token=abc", false)]
    [InlineData("login", "?token=abc", false)]
    public void Reset_link_is_recognised_whatever_the_sign_in_state(string path, string query, bool expected)
        => Assert.Equal(expected, IPop.Web.App.IsResetLink(path, query));

    private static IConfiguration Config(string? publicWeb) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["Cors:WebOrigins:0"] = "https://ipop.santos.co.id",
            ["Cors:WebOrigins:1"] = "http://192.168.2.89",
            ["App:PublicWebUrl"] = publicWeb,
        }).Build();

    private static HttpContext From(string origin)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers.Origin = origin;
        return http;
    }

    // Asked from the LAN address: the link was http://192.168.2.89/..., which a phone or a home PC cannot open.
    [Fact]
    public void Link_uses_the_public_address_even_when_asked_from_the_lan_address()
        => Assert.Equal("https://ipop.santos.co.id/reset-password",
            AuthEndpoints.ResetUrlBase(From("http://192.168.2.89"), Config("https://ipop.santos.co.id/")));

    [Fact]
    public void Without_a_public_address_the_link_follows_an_allowed_origin()
        => Assert.Equal("http://192.168.2.89/reset-password",
            AuthEndpoints.ResetUrlBase(From("http://192.168.2.89"), Config(null)));

    [Fact]
    public void Unknown_origin_is_never_used_for_the_link()
        => Assert.Equal("https://ipop.santos.co.id/reset-password",
            AuthEndpoints.ResetUrlBase(From("https://evil.example"), Config(null)));
}
