using System.Net;
using System.Net.Http.Headers;
using IPop.WebHost;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPop.Tests;

/// /download/android/{file} (WebHost): only versioned APK names, anonymous, range, no way out of the folder.
public class AndroidDownloadTests
{
    private static readonly byte[] Apk = Enumerable.Range(0, 200).Select(i => (byte)i).ToArray();

    [Theory]
    [InlineData("ipop-1.apk", true)]
    [InlineData("ipop-12.apk", true)]
    [InlineData("ipop-123456789.apk", true)]
    [InlineData("ipop-1234567890.apk", false)]   // too long
    [InlineData("ipop.apk", false)]
    [InlineData("ipop-.apk", false)]
    [InlineData("ipop-1.apk.exe", false)]
    [InlineData("ipop-1.apk\n", false)]
    [InlineData("ipop-1.APK", false)]
    [InlineData("IPOP-1.apk", false)]
    [InlineData("ipop-1a.apk", false)]
    [InlineData("ipop-\u0661.apk", false)]       // non-ASCII digit
    [InlineData("../ipop-1.apk", false)]
    [InlineData("sub/ipop-1.apk", false)]
    [InlineData("sub\\ipop-1.apk", false)]
    [InlineData("release.json", false)]
    [InlineData("latest.json", false)]
    [InlineData("", false)]
    public void Name_whitelist(string file, bool allowed) => Assert.Equal(allowed, AndroidDownload.FileAllowed(file));

    private static async Task<(WebApplication App, HttpClient Http, string Dir)> Host(params (string, string?)[] extra)
    {
        var root = Directory.CreateTempSubdirectory("ipop-wh-").FullName;
        var dir = Path.Combine(root, "android");
        Directory.CreateDirectory(dir);
        var wwwroot = Path.Combine(root, "wwwroot");
        Directory.CreateDirectory(wwwroot);
        File.WriteAllText(Path.Combine(wwwroot, "index.html"), "<!doctype html><title>spa</title>");
        File.WriteAllBytes(Path.Combine(dir, "ipop-7.apk"), Apk);
        File.WriteAllText(Path.Combine(dir, "release.json"), "{\"secret\":1}");
        File.WriteAllText(Path.Combine(root, "outside-ipop-1.apk"), "outside");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root, WebRootPath = wwwroot, EnvironmentName = "Production" });
        builder.Configuration.AddInMemoryCollection(new[] { ("AndroidApp:ReleaseDir", (string?)dir) }.Concat(extra)
            .Select(p => new KeyValuePair<string, string?>(p.Item1, p.Item2)));
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        HostPipeline.Configure(app, staticAssets: false);
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) }, dir);
    }

    [Fact]
    public async Task Serves_the_file_anonymously_with_head_and_range()
    {
        var (app, http, _) = await Host();
        await using var _a = app;
        var get = await http.GetAsync("/download/android/ipop-7.apk");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal("application/vnd.android.package-archive", get.Content.Headers.ContentType!.MediaType);
        Assert.Equal("no-cache", get.Headers.CacheControl!.ToString());
        Assert.Equal(Apk, await get.Content.ReadAsByteArrayAsync());

        var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/download/android/ipop-7.apk"));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal(Apk.Length, head.Content.Headers.ContentLength);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());

        var range = new HttpRequestMessage(HttpMethod.Get, "/download/android/ipop-7.apk");
        range.Headers.Range = new RangeHeaderValue(10, 19);
        var part = await http.SendAsync(range);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(Apk[10..20], await part.Content.ReadAsByteArrayAsync());
        Assert.Equal("bytes 10-19/200", part.Content.Headers.ContentRange!.ToString());
    }

    [Theory]
    [InlineData("/download/android/ipop-8.apk")]            // right shape, not there
    [InlineData("/download/android/release.json")]          // in the folder, wrong name
    [InlineData("/download/android/ipop.apk")]
    [InlineData("/download/android/ipop-7.apk.exe")]
    [InlineData("/download/android/..%2Foutside-ipop-1.apk")]
    [InlineData("/download/android/%2e%2e%2Foutside-ipop-1.apk")]
    [InlineData("/download/android/sub%2Fipop-7.apk")]
    [InlineData("/download/android/..%5Coutside-ipop-1.apk")]
    [InlineData("/download/android/ipop-7.apk%00.txt")]
    public async Task Anything_else_is_not_served(string path)
    {
        var (app, http, _) = await Host();
        await using var _a = app;
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
        {
            var res = await http.SendAsync(new HttpRequestMessage(method, path));
            Assert.NotEqual(HttpStatusCode.OK, res.StatusCode);
            if (method == HttpMethod.Get)
            {
                var body = await res.Content.ReadAsStringAsync();
                Assert.DoesNotContain("secret", body);
                Assert.DoesNotContain("outside", body);
            }
        }
    }

    [Fact]
    public async Task Other_methods_and_a_missing_folder_do_not_serve()
    {
        var (app, http, dir) = await Host();
        await using var _a = app;
        Assert.NotEqual(HttpStatusCode.OK, (await http.PostAsync("/download/android/ipop-7.apk", new ByteArrayContent([]))).StatusCode);
        Directory.Delete(dir, true);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/download/android/ipop-7.apk")).StatusCode);
    }

    [Fact]
    public async Task The_old_apk_route_is_unchanged()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipop-old-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var old = Path.Combine(root, "ipop.apk");
        File.WriteAllBytes(old, [0x50, 0x4B, 3, 4]);
        var (app, http, _) = await Host(("AndroidApp:ApkPath", old));
        await using var _a = app;
        var res = await http.GetAsync("/download/ipop.apk");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("ipop.apk", res.Content.Headers.ContentDisposition!.FileName);
        Assert.Equal(4, (await res.Content.ReadAsByteArrayAsync()).Length);
    }
}
