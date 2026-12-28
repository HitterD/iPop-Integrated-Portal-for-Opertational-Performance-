using System.Net;
using System.Text;
using IPop.Application.Files;
using IPop.Infrastructure.Files;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPop.Tests.NasConnect;

/// BIGIS #55 E/B8: the DSM login goes as a POST form; the password is never part of a URL.
public class NasLoginPostTests
{
    private sealed class Capture(string json) : HttpMessageHandler
    {
        public HttpRequestMessage? Request;
        public string? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static HttpSynologyGateway Gateway(Capture h) => new(new HttpClient(h), new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Synology:Servers:spj"] = "https://nas.test:30001" }).Build());

    [Fact]
    public async Task Login_is_a_post_form_and_the_url_has_no_secrets()
    {
        var h = new Capture("""{"success":true,"data":{"sid":"abc"}}""");

        var sid = await Gateway(h).AuthAsync("spj", "alice@corp", "p&ss=w0rd?", default);

        Assert.Equal("abc", sid);
        Assert.Equal(HttpMethod.Post, h.Request!.Method);
        Assert.Equal("https://nas.test:30001/webapi/auth.cgi", h.Request.RequestUri!.ToString());
        Assert.Equal("application/x-www-form-urlencoded", h.Request.Content!.Headers.ContentType!.MediaType);
        var form = h.Body!.Split('&').Select(kv => kv.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
        Assert.Equal("SYNO.API.Auth", form["api"]);
        Assert.Equal("login", form["method"]);
        Assert.Equal("alice@corp", form["account"]);
        Assert.Equal("p&ss=w0rd?", form["passwd"]);
        Assert.Equal("FileStation", form["session"]);
        Assert.Equal("sid", form["format"]);
    }

    [Fact]
    public async Task Logout_ends_only_the_given_session_and_keeps_it_out_of_the_url()
    {
        var h = new Capture("""{"success":true}""");

        await Gateway(h).LogoutAsync("spj", "a-b_c", default);

        Assert.Equal(HttpMethod.Post, h.Request!.Method);
        Assert.Equal("https://nas.test:30001/webapi/auth.cgi", h.Request.RequestUri!.ToString());
        Assert.Equal("api=SYNO.API.Auth&version=3&method=logout&session=FileStation&_sid=a-b_c", h.Body);
    }

    [Fact]
    public async Task Refusal_code_from_the_post_is_mapped()
    {
        var h = new Capture("""{"success":false,"error":{"code":407}}""");

        var ex = await Assert.ThrowsAsync<SynoException>(() => Gateway(h).AuthAsync("spj", "alice", "pw", default));

        Assert.Equal(407, ex.Code);
        Assert.Equal(NasFailure.IpBlocked, ex.Failure);
        Assert.False(ex.IsAuthFailure);
    }
}
