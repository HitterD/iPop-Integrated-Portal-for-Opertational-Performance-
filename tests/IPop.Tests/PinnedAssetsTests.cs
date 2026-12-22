using IPop.WebHost;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace IPop.Tests;

/// Files index.html names with a ?v= are cached for good (BIGIS 411): every open used to revalidate about 230 of them.
/// Anything else keeps its own headers, above all a ?v= this build does not know (an old pod during a rolling deploy).
public class PinnedAssetsTests
{
    private static async Task<(WebApplication App, HttpClient Http)> Host(string env)
    {
        var root = Directory.CreateTempSubdirectory("ipop-pinned").FullName;
        Directory.CreateDirectory(Path.Combine(root, "js"));
        File.WriteAllText(Path.Combine(root, "index.html"),
            """<link rel="stylesheet" href="js/a.css?v=1" /><script src="js/a.js?v=20261222-x"></script><script src="js/plain.js"></script><script src="js/gone.js?v=1"></script>""");
        foreach (var f in new[] { "a.css", "a.js", "plain.js" }) File.WriteAllText(Path.Combine(root, "js", f), "/**/");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root, WebRootPath = root, EnvironmentName = env });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        HostPipeline.Configure(app, staticAssets: false);
        app.UseStaticFiles();
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    [Theory]
    [InlineData("/js/a.js?v=20261222-x", true)]
    [InlineData("/js/a.css?v=1", true)]
    [InlineData("/js/a.js?v=20261223-next", false)]
    [InlineData("/js/a.js", false)]
    [InlineData("/js/plain.js", false)]
    [InlineData("/js/gone.js?v=1", false)]
    [InlineData("/", false)]
    [InlineData("/index.html", false)]
    public async Task Only_the_exact_addresses_of_this_index_are_immutable(string url, bool immutable)
    {
        var (app, http) = await Host("Production");
        await using var _ = app;
        var res = await http.GetAsync(url);
        Assert.Equal(immutable, res.Headers.CacheControl?.ToString().Contains("immutable") == true);
    }

    [Fact]
    public async Task Development_never_pins()
    {
        var (app, http) = await Host("Development");
        await using var _ = app;
        Assert.DoesNotContain("immutable", (await http.GetAsync("/js/a.js?v=20261222-x")).Headers.CacheControl?.ToString() ?? "");
    }
}
