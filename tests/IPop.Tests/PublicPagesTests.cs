using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using IPop.WebHost;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace IPop.Tests;

/// /about (home page) and /privacy (privacy policy): public static pages, readable without signing in.
/// The real WebHost pipeline over the real wwwroot, no token, no redirects.
public class PublicPagesTests
{
    private static async Task<(WebApplication App, HttpClient Http)> Host()
    {
        var wwwroot = Path.Combine(NotifierLinkTests.RepoRoot(), "src", "IPop.Web", "wwwroot");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = Path.GetDirectoryName(wwwroot)!, WebRootPath = wwwroot, EnvironmentName = "Production",
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        HostPipeline.Configure(app, staticAssets: false);
        await app.StartAsync();
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(app.Urls.First()) };
        return (app, http);
    }

    [Theory]
    [InlineData("/about")]
    [InlineData("/about/")]
    [InlineData("/privacy")]
    [InlineData("/privacy/")]
    [InlineData("/ABOUT")]
    public async Task Page_is_200_html_without_a_token_and_without_a_redirect(string path)
    {
        var (app, http) = await Host();
        await using var _ = app;
        Assert.Null(http.DefaultRequestHeaders.Authorization);
        var res = await http.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);   // not 301/302 to /login, not the SPA shell
        Assert.Equal("text/html", res.Content.Headers.ContentType!.MediaType);
        Assert.Equal("utf-8", res.Content.Headers.ContentType.CharSet);
        var html = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain("blazor.webassembly", html);
        Assert.DoesNotContain("<script", html);   // readable by a crawler as is, no JavaScript needed
        Assert.Contains("<title>", html);
        Assert.Contains("iPop", html);
    }

    [Fact]
    public async Task Headers_cache_briefly_and_keep_the_security_headers()
    {
        var (app, http) = await Host();
        await using var _ = app;
        var res = await http.GetAsync("/privacy");
        Assert.Equal("public, max-age=300", res.Headers.CacheControl!.ToString());
        Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("SAMEORIGIN", res.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("frame-ancestors 'self'", res.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("strict-origin-when-cross-origin", res.Headers.GetValues("Referrer-Policy").Single());
        Assert.False(res.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Head_works_and_other_verbs_do_not()
    {
        var (app, http) = await Host();
        await using var _ = app;
        var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/about"));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.True(head.Content.Headers.ContentLength > 1000);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await http.PostAsync("/about", new StringContent(""))).StatusCode);
    }

    [Fact]
    public async Task Privacy_policy_describes_the_outlook_calendar_connection_and_has_the_contact()
    {
        var (app, http) = await Host();
        await using var _ = app;
        var html = await http.GetStringAsync("/privacy");
        Assert.Contains("<h1>Privacy Policy</h1>", html);
        Assert.Contains("Outlook Calendar", html);
        Assert.Contains("App Password", html);
        Assert.Contains("Calendar settings", html);
        Assert.Contains("Disconnect", html);
        Assert.Contains("administrator@santosjayaabadi.co.id", html);
        // Company commitments (owner, 29 Dec 2026): worded exactly, do not soften or drop.
        Assert.Contains("We do not use it for advertising, profiling or marketing, we do not sell it, and we do not use it to train artificial-intelligence or machine-learning models. We do not share it with third parties.", html);
        // The numbered headings and the table of contents stay in step: 1..n, every link has its heading.
        var toc = Regex.Matches(html, "<li><a href=\"#([a-z-]+)\">").Select(m => m.Groups[1].Value).ToList();
        var headings = Regex.Matches(html, "<h2 id=\"([a-z-]+)\">(\\d+)\\. ").ToList();
        Assert.Equal(toc, headings.Select(m => m.Groups[1].Value));
        Assert.Equal(Enumerable.Range(1, toc.Count).Select(n => n.ToString()), headings.Select(m => m.Groups[2].Value));
    }

    /// Owner, 29 Dec 2026: Google verification is not pursued and Google Calendar is not offered.
    [Theory]
    [InlineData("about.html")]
    [InlineData("privacy.html")]
    public void Public_pages_do_not_mention_google(string file)
    {
        var html = File.ReadAllText(Path.Combine(NotifierLinkTests.RepoRoot(), "src", "IPop.Web", "wwwroot", file));
        Assert.DoesNotContain("google", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Limited Use", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task About_describes_the_app_as_iPop_and_links_to_the_policy()
    {
        var (app, http) = await Host();
        await using var _ = app;
        var html = await http.GetStringAsync("/about");
        Assert.Contains("<h1>About iPop</h1>", html);
        Assert.Contains("PT Santos Jaya Abadi", html);
        Assert.Contains("Outlook Calendar", html);
        Assert.Contains("read-only", html);
        Assert.Contains("href=\"/privacy\"", html);
        Assert.DoesNotContain("IPop", html.Replace("iPop", ""), StringComparison.Ordinal);   // always spelt "iPop"
    }

    [Fact]
    public async Task Stylesheet_and_logos_the_pages_use_are_published_and_other_routes_still_reach_the_spa()
    {
        var (app, http) = await Host();
        await using var _ = app;
        foreach (var file in new[] { "about.html", "privacy.html" })
        {
            var html = File.ReadAllText(Path.Combine(app.Environment.WebRootPath, file));
            foreach (Match m in Regex.Matches(html, "(?:href|src)=\"(/[^\"?#]+)"))
                if (!m.Groups[1].Value.StartsWith("/about") && !m.Groups[1].Value.StartsWith("/privacy") && m.Groups[1].Value != "/login")
                    Assert.True(File.Exists(Path.Combine(app.Environment.WebRootPath, m.Groups[1].Value.TrimStart('/'))), $"{file} links a missing file {m.Groups[1].Value}");
        }
        // Only the two public pages are special: /login, a deeper path and a look-alike still get the Blazor shell.
        foreach (var path in new[] { "/login", "/privacy/extra", "/privacy-notes" })
        {
            var res = await http.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Contains("id=\"app\"", await res.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public void Login_page_links_to_privacy_with_a_full_page_load()
    {
        var login = File.ReadAllText(Path.Combine(NotifierLinkTests.RepoRoot(), "src", "IPop.Web", "Pages", "Login.razor"));
        Assert.Contains("<a href=\"/privacy\" target=\"_top\">Privacy</a>", login);   // _top: Blazor's router must not intercept a non-Blazor page
    }
}
