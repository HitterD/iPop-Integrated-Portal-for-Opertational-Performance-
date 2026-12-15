using System.Net;
using IPop.Application.Files;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests.NasConnect;

/// BIGIS #55 Web logic (no visual change): B7 timeouts, B3/B4/B5 texts, honest site lines.
public class NasWebClientTests
{
    private sealed class Scripted(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> step) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return step(request, ct);
        }
    }

    private static (HttpClient, Scripted) Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> step)
    {
        var inner = new Scripted(step);
        var handler = new ResilientHandler(inner) { Delay = (_, _) => Task.CompletedTask };
        return (new HttpClient(handler) { BaseAddress = new Uri("http://ipop.test/") }, inner);
    }

    [Theory]
    [InlineData("api/files?server=krw&path=/x")]
    [InlineData("api/files/shares?server=krw")]
    [InlineData("api/files/status")]
    public async Task Nas_reads_are_sent_once_and_a_502_is_not_retried(string url)
    {
        var (http, inner) = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)));

        var res = await http.GetAsync(url);

        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task A_slow_nas_read_is_not_cut_at_15_seconds()
    {
        Assert.True(ResilientHandler.NasReadTimeout >= TimeSpan.FromSeconds(60));
        Assert.True(ResilientHandler.NasReadTimeout < TimeSpan.FromSeconds(100));   // under HttpClient's default
        // A stall surfaces once as a timeout instead of three resends.
        var (http, inner) = Client((_, _) => throw new TaskCanceledException("stalled"));
        await Assert.ThrowsAsync<TimeoutException>(() => http.GetAsync("api/files/shares?server=krw"));
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task Other_reads_keep_their_retries()
    {
        var (http, inner) = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)));
        await http.GetAsync("api/dashboard");
        Assert.Equal(1 + ResilientHandler.MaxRetries, inner.Calls);
    }

    [Theory]
    [InlineData("ip_blocked", "blocked iPop")]
    [InlineData("password_expired", "expired")]
    [InlineData("otp_required", "verification code")]
    [InlineData("bad_credentials", "did not accept")]
    [InlineData(null, "could not check")]
    public void Credential_errors_name_the_cause(string? reason, string expected)
    {
        Assert.Contains(expected, FileSiteText.CredentialError(reason), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Exception", FileSiteText.CredentialError(reason));
    }

    private static readonly CredentialStatusDto Row = new(true, false, "alice", "krw");

    [Fact]
    public void A_stored_row_is_signed_in_not_connected()
    {
        var unchecked_ = new SiteStatusDto("krw", SiteStates.Unchecked, "alice", null, null);
        Assert.Equal(("on", "Signed in as alice"), FileSiteText.SiteLine(null, Row, unchecked_));
        Assert.Equal(("on", "Connected as alice"), FileSiteText.SiteLine(null, Row, unchecked_ with { State = SiteStates.Connected }));
    }

    [Theory]
    [InlineData(SiteStates.Slow, "err", "Slow or not answering")]
    [InlineData(SiteStates.Blocked, "warn", "Blocked by the NAS, contact ICT")]
    [InlineData(SiteStates.Held, "warn", "Paused after failed sign-ins")]
    [InlineData(SiteStates.PasswordExpired, "warn", "Password expired, change it in DSM")]
    [InlineData(SiteStates.NeedsLogin, "warn", "Password no longer accepted")]
    public void Live_status_wins_over_the_row(string state, string css, string text)
    {
        var s = new SiteStatusDto("krw", state, "alice", "m", null);
        Assert.Equal((css, text), FileSiteText.SiteLine(null, Row, s));
    }

    [Fact]
    public void Connect_all_results_say_why()
    {
        Assert.Equal(("warn", "Blocked by the NAS, contact ICT"),
            FileSiteText.SiteLine(new SiteConnectResultDto("spj", "blocked", "x", "ip_blocked"), null, null));
        Assert.Equal(("warn", "Password expired, change it in DSM"),
            FileSiteText.SiteLine(new SiteConnectResultDto("spj", "rejected", "x", "password_expired"), null, null));
        Assert.Equal(("on", "Kept existing sign-in (alice)"),
            FileSiteText.SiteLine(new SiteConnectResultDto("krw", "rejected", "x", "bad_credentials"), Row, null));
    }

    [Fact]
    public void A_failed_share_list_stops_saying_loading()
    {
        Assert.Equal("Loading…", FileSiteText.ShareHint("on", null));
        var hint = FileSiteText.ShareHint("on", "unreachable");
        Assert.DoesNotContain("Loading", hint);
        Assert.Contains("try again", hint);
    }

    [Fact]
    public void Load_error_detail_follows_the_cause()
    {
        Assert.Equal("The NAS didn't answer. It may be busy or offline.", FileSiteText.LoadErrorDetail(null));
        var blocked = new SiteStatusDto("spj", SiteStates.Blocked, "a", NasFailures.Message("ip_blocked"), null);
        Assert.Equal(NasFailures.Message("ip_blocked"), FileSiteText.LoadErrorDetail(blocked));
        Assert.Equal("ip_blocked", FileSiteText.FailureCode(blocked));
        Assert.Null(FileSiteText.FailureCode(blocked with { State = SiteStates.Connected }));
    }
}
