using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Application.News;
using IPop.Web.Components.News;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Audit A10: a card shows the cover from the address in the list; the manifest is only the way back.
public class NewsCoverThumbTests
{
    private static readonly Guid Post = Guid.NewGuid(), Media = Guid.NewGuid();
    private static string Path(string ticket) => $"/api/news/composer/media/{Media}?t={ticket}";

    private sealed class Manifest : HttpMessageHandler
    {
        public int Asked;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Asked++;
            Assert.Equal($"/api/news/composer/posts/{Post}/media", req.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = JsonContent.Create(new[] { new NewsComposerMediaDto(Media, "image", "c", "image/png", 1, 0, false, "post", Post, Path("fresh")) }) });
        }
    }

    private static (BunitContext, Manifest) Ctx()
    {
        var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var api = new Manifest();
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(http); ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        return (ctx, api);
    }

    [Fact]
    public void The_address_from_the_list_is_shown_at_once_and_kept_when_the_list_refreshes()
    {
        var (ctx, api) = Ctx(); using var _ = ctx;
        var cut = ctx.Render<NewsCoverThumb>(p => p.Add(x => x.PostId, Post).Add(x => x.MediaId, Media).Add(x => x.CoverUrl, Path("one")).Add(x => x.Small, true));
        Assert.Equal("http://localhost" + Path("one") + "&thumb=true", cut.Find("img").GetAttribute("src"));

        cut.Render(p => p.Add(x => x.CoverUrl, Path("two")));

        Assert.Contains("t=one", cut.Find("img").GetAttribute("src"));
        Assert.Equal(0, api.Asked);
    }

    [Fact]
    public void An_address_that_ran_out_is_renewed_once()
    {
        var (ctx, api) = Ctx(); using var _ = ctx;
        var cut = ctx.Render<NewsCoverThumb>(p => p.Add(x => x.PostId, Post).Add(x => x.MediaId, Media).Add(x => x.CoverUrl, Path("old")));

        cut.Find("img").TriggerEvent("onerror", new Microsoft.AspNetCore.Components.Web.ErrorEventArgs());
        cut.WaitForAssertion(() => Assert.Equal("http://localhost" + Path("fresh"), cut.Find("img").GetAttribute("src")));
        cut.Find("img").TriggerEvent("onerror", new Microsoft.AspNetCore.Components.Web.ErrorEventArgs());

        Assert.Equal(1, api.Asked);   // a picture that is really gone does not loop
    }

    [Fact]
    public void Without_an_address_the_manifest_is_asked_as_before()
    {
        var (ctx, api) = Ctx(); using var _ = ctx;
        var cut = ctx.Render<NewsCoverThumb>(p => p.Add(x => x.PostId, Post).Add(x => x.MediaId, Media));
        cut.WaitForAssertion(() => Assert.Contains("t=fresh", cut.Find("img").GetAttribute("src")));
        Assert.Equal(1, api.Asked);
    }
}
