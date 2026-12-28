using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using IPop.Application.Files;
using IPop.Infrastructure.Files;
using IPop.Web.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPop.Tests.NasConnect;

/// Item 62 group 4 (audit C-1..C-4): a NAS failure says what really happened, and an iPop failure is not blamed on the NAS.
public class NasCauseTests
{
    // ── C-4: the cause classifier ──

    [Fact]
    public void Transport_errors_are_told_apart()
    {
        static HttpRequestException Http(Exception inner) => new("x", inner);
        Assert.Equal("refused", NasCause.From(Http(new SocketException((int)SocketError.ConnectionRefused))));
        Assert.Equal("dns", NasCause.From(Http(new SocketException((int)SocketError.HostNotFound))));
        Assert.Equal("no_route", NasCause.From(Http(new SocketException((int)SocketError.HostUnreachable))));
        Assert.Equal("tls", NasCause.From(Http(new AuthenticationException("pin mismatch"))));
        Assert.Equal("timeout", NasCause.From(new TaskCanceledException("t", new TimeoutException())));
        Assert.Equal("timeout", NasCause.From(new TimeoutException()));
        Assert.Equal("network", NasCause.From(new IOException("reset")));
        Assert.Equal("bad_reply", NasCause.From(new System.Text.Json.JsonException("html")));
        Assert.Equal("http_403", NasCause.From(new HttpRequestException("x", null, HttpStatusCode.Forbidden)));
        Assert.Equal("other", NasCause.From(new InvalidOperationException()));
    }

    [Fact]
    public void Causes_have_short_english_wording()
    {
        Assert.Equal("timed out", NasCause.Describe("timeout"));
        Assert.Equal("HTTP 403", NasCause.Describe("http_403"));
        Assert.Equal(403, NasCause.HttpStatus("http_403"));
        Assert.Null(NasCause.HttpStatus("timeout"));
        Assert.Null(NasCause.Describe(null));
    }

    // ── C-1 / C-3: the gateway ──

    private sealed class Answer(HttpStatusCode code, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "text/html") });
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "http_403")]
    [InlineData(HttpStatusCode.BadGateway, "http_502")]
    public async Task A_dsm_http_error_is_an_answer_with_its_status_not_silence(HttpStatusCode code, string cause)
    {
        var gw = new HttpSynologyGateway(new HttpClient(new Answer(code, "<html>blocked</html>")), new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Synology:Servers:krw"] = "https://nas.test:30001" }).Build());

        var ex = await Assert.ThrowsAsync<SynoException>(() => gw.AuthAsync("krw", "u", "p", default));

        Assert.Equal(NasFailure.Other, ex.Failure);
        Assert.Equal(cause, ex.Cause);
        Assert.Equal($"NAS answered HTTP {(int)code}", ex.Message);
    }

    // ── C-4 through the service: status cause, brake rules, shared 30 s mark ──

    private static async Task<Guid> StoredUser(NasHarness h, string nik)
    {
        var user = h.Tdb.AddUser(nik);
        await h.Svc().SetCredentialAsync(user.Id, "krw", "u" + nik, "pw", default);
        h.Cache.Remove(user.Id, "krw");
        h.Cache.ForgetOutcome(user.Id, "krw");
        h.Cache.MarkReachable("krw");
        h.Gw.Logins.Clear();
        return user.Id;
    }

    [Fact]
    public async Task A_refused_connection_is_reported_with_its_cause()
    {
        using var h = new NasHarness();
        var me = await StoredUser(h, "99401");
        h.Gw.OnAuth = (_, _, _, _) => throw new HttpRequestException("x", new SocketException((int)SocketError.ConnectionRefused));

        var s = await h.Svc().CheckSiteAsync(me, "krw", default);

        Assert.Equal(SiteStates.Slow, s.State);
        Assert.Equal("refused", s.Cause);
        Assert.NotNull(s.CheckedAtUtc);
    }

    [Fact]
    public async Task An_http_error_is_a_nas_error_with_the_status_and_does_not_feed_the_brake()
    {
        using var h = new NasHarness();
        var me = await StoredUser(h, "99402");
        h.Gw.OnAuth = (_, _, _, _) => throw new SynoException("NAS answered HTTP 403", failure: NasFailure.Other) { Cause = "http_403" };

        var s = await h.Svc().CheckSiteAsync(me, "krw", default);

        Assert.Equal(SiteStates.Error, s.State);
        Assert.Equal("http_403", s.Cause);
        // DSM never saw a password: repeated HTTP errors must not trip the sign-in brake (PR #19 rules unchanged).
        for (var i = 0; i < h.Cache.Brake.Options.MaxFailures + 2; i++)
        {
            h.Cache.MarkReachable("krw");
            h.Cache.ForgetOutcome(me, "krw");
            await h.Svc().CheckSiteAsync(me, "krw", default);
        }
        Assert.False(h.Cache.Brake.IsHeld("krw", out _, out _));
        Assert.False(h.Cache.Brake.IsActorHeld("krw", me.ToString()));
    }

    [Fact]
    public async Task Another_users_failure_is_shown_with_the_time_and_cause_iPop_checked()
    {
        using var h = new NasHarness();
        var first = await StoredUser(h, "99403");
        var second = await StoredUser(h, "99404");
        h.Gw.OnAuth = (_, _, _, _) => throw new HttpRequestException("x", new AuthenticationException("pin"));
        await h.Svc().CheckSiteAsync(first, "krw", default);
        h.Gw.Logins.Clear();

        var s = await h.Svc().CheckSiteAsync(second, "krw", default);

        Assert.Empty(h.Gw.Logins);                       // the 30 s protection still holds: the NAS is not asked again
        Assert.Equal(SiteStates.Slow, s.State);
        Assert.Equal("tls", s.Cause);
        Assert.InRange(s.CheckedAtUtc!.Value, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);
    }

    // ── C-2 / wording on the client ──

    [Fact]
    public void An_ipop_error_is_not_blamed_on_the_nas()
    {
        var st = NasSiteView.AfterCheck("krw", null, NasSiteView.IpopCause(502));
        Assert.Equal(SiteStates.CheckFailed, st.State);
        Assert.Equal("ipop", NasSiteView.KeyFor(st, new CredentialStatusDto(true, false, "d", "krw"), false));

        var v = NasSiteView.For("ipop", "KRW", null, st);
        Assert.Equal("Couldn't check (iPop error)", v.Title);
        Assert.Contains("HTTP 502", v.Why);
        Assert.DoesNotContain("No reply", v.Side);
        Assert.Equal("ipop_timeout", NasSiteView.IpopCause(null, new TaskCanceledException()));
        Assert.Equal("ipop_json", NasSiteView.IpopCause(null, new System.Text.Json.JsonException()));
        Assert.Equal("ipop_network", NasSiteView.IpopCause(null, new HttpRequestException()));
    }

    [Fact]
    public void Not_answering_says_when_iPop_checked_and_the_ticket_names_the_cause()
    {
        var at = new DateTime(2026, 12, 15, 7, 32, 0, DateTimeKind.Utc);
        var st = new SiteStatusDto("krw", SiteStates.Slow, "d", null, at, "refused");

        var v = NasSiteView.For("timeout", "KRW", null, st);

        Assert.Equal("Not answering", v.Title);
        Assert.Contains($"(checked {at.ToLocalTime():HH:mm} by iPop)", v.Side);
        Assert.Contains("connection refused", v.Why);
        var (_, body) = v.IctTicket("KRW", "SJA Karawang", "10.12.2.6", at, DateTime.UtcNow);
        Assert.Contains("Cause: connection refused (refused)", body);

        var http = NasSiteView.For("error", "KRW", null, new("krw", SiteStates.Error, "d", null, at, "http_403"));
        Assert.Contains("HTTP 403", http.Side);
        Assert.Contains("Cause: HTTP 403 (http_403)", http.IctTicket("KRW", "SJA Karawang", "10.12.2.6", at, DateTime.UtcNow).Description);
    }
}
