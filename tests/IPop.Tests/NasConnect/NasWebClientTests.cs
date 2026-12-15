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

    [Theory]
    [InlineData("/api/files/shares?server=krw", true)]
    [InlineData("http://ipop.test/api/files?server=krw&path=/a", true)]
    [InlineData("/api/dashboard", false)]
    public void Shell_banner_ignores_nas_reads(string url, bool nas) => Assert.Equal(nas, FileSiteText.IsNasRequest(url));
}
