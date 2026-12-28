using System.Net.Http.Json;
using Bunit;
using IPop.Web.Components.News;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace IPop.Tests;

/// Audit A10: what 20 covers on the News home cost, from the rendered page down to the NAS.
public class NewsCoverPerfTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Home_with_20_covers()
    {
        using var t = new TestDb();
        await using var host = await NewsCoverHost.StartAsync(t);
        var author = t.AddAdmin("AUTH");
        var reader = t.AddUser("READER");
        var photo = NewsCoverHost.Photo();
        for (var i = 0; i < 20; i++) host.AddPost(author.Id, i, photo);

        for (var visit = 1; visit <= 2; visit++)
        {
            host.Hits.Clear(); host.NasDownloads.Clear();
            using var api = host.ClientFor(reader);
            using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
            ctx.Services.AddSingleton(api); ctx.Services.AddSingleton(new AuthState(api, ctx.JSInterop.JSRuntime));
            var feed = (await api.GetFromJsonAsync<PagedNewsResult<NewsSummaryDto>>("/api/news"))!;
            var home = ctx.Render<NewsHome>(p => p.Add(x => x.Items, feed.Items));
            var grid = ctx.Render<NewsAllNews>(p => p.Add(x => x.Feed, feed.Items).Add(x => x.FeedTotal, 20));
            string[] Srcs() => [.. home.FindAll("img.news-cover-thumb").Concat(grid.FindAll("img.news-cover-thumb")).Select(e => e.GetAttribute("src")!)];
            home.WaitForAssertion(() => Assert.Equal(5, home.FindAll("img.news-cover-thumb").Count), TimeSpan.FromSeconds(30));
            grid.WaitForAssertion(() => Assert.Equal(15, grid.FindAll("img.news-cover-thumb").Count), TimeSpan.FromSeconds(30));

            long bytes = 0;
            using var browser = new HttpClient();   // an <img> sends no bearer token
            foreach (var src in Srcs()) bytes += (await browser.GetByteArrayAsync(src)).Length;

            var covers = host.Hits.Where(h => h.Path != "/api/news").ToList();
            output.WriteLine($"visit {visit}: cover requests {covers.Count}, list queries {host.Hits.First().Queries}, cover queries {covers.Sum(h => h.Queries)}, "
                + $"detail builds {covers.Sum(h => h.Details)}, cover bytes {bytes:N0}, NAS downloads {host.NasDownloads.Count}, original {photo.Length:N0}");
            // Before: 40 requests, 740 queries, 40 detail builds, 20 full-size originals from the NAS on every visit.
            Assert.Equal(20, covers.Count);
            Assert.Equal(0, covers.Sum(h => h.Details));
            Assert.True(host.Hits.First().Queries <= 14, "the list itself must not get more expensive");
            Assert.True(covers.Sum(h => h.Queries) <= (visit == 1 ? 260 : 145), $"{covers.Sum(h => h.Queries)} cover queries");
            Assert.Equal(visit == 1 ? 20 : 1, host.NasDownloads.Count);   // the featured banner keeps its original
            Assert.True(bytes < photo.Length * 20 / 2, $"{bytes} bytes");
        }
    }
}
