using System.Net;
using System.Net.Http.Json;
using IPop.Core.Entities;
using IPop.Web.Models;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using IPop.Api.Endpoints;
using Xunit;

namespace IPop.Tests;

/// Audit A10: the address in the list and the cached card-size copy never widen who can see a cover.
public class NewsCoverAccessTests
{
    private static async Task<string> CoverUrl(NewsCoverHost host, User u, Guid postId)
    {
        using var api = host.ClientFor(u);
        var feed = (await api.GetFromJsonAsync<PagedNewsResult<NewsSummaryDto>>("/api/news"))!;
        return host.Url + feed.Items.Single(p => p.Id == postId).CoverUrl;
    }

    [Fact]
    public async Task A_cached_copy_is_refused_as_soon_as_the_reader_loses_access()
    {
        using var t = new TestDb();
        await using var host = await NewsCoverHost.StartAsync(t);
        var (author, reader) = (t.AddAdmin("AUTH"), t.AddUser("READER"));
        var post = host.AddPost(author.Id, 1, NewsCoverHost.Photo());
        var url = await CoverUrl(host, reader, post.Id) + "&thumb=true";
        using var browser = new HttpClient();

        using (var ok = await browser.GetAsync(url))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal("image/webp", ok.Content.Headers.ContentType!.MediaType);
            Assert.True(ok.Headers.CacheControl!.NoStore);   // shared PCs: the browser keeps nothing
        }
        Assert.Single(host.NasDownloads);

        async Task Refused(Action deny, Action allow)
        {
            deny(); t.Db.SaveChanges();
            Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync(url)).StatusCode);
            allow(); t.Db.SaveChanges();
            Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync(url)).StatusCode);
        }
        var media = t.Db.NewsComposerMedia.Single();
        await Refused(() => post.Status = "draft", () => post.Status = "published");
        await Refused(() => post.PublishAt = DateTime.UtcNow.AddHours(1), () => post.PublishAt = null);
        await Refused(() => reader.IsActive = false, () => reader.IsActive = true);
        await Refused(() => media.DeletedAt = DateTime.UtcNow, () => media.DeletedAt = null);
        var target = new NewsTarget { Id = Guid.NewGuid(), NewsPostId = post.Id, Kind = "user", Value = author.Id.ToString("D") };
        await Refused(() => t.Db.NewsTargets.Add(target), () => t.Db.NewsTargets.Remove(target));
        Assert.Single(host.NasDownloads);   // every allowed answer after the first came from the cache

        // The address is for this picture only, and is nothing without its ticket.
        var other = host.AddPost(author.Id, 2, [1, 2, 3]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync(url.Replace(post.CoverMediaId!.Value.ToString(), other.CoverMediaId!.Value.ToString()))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync($"{host.Url}/api/news/composer/media/{post.CoverMediaId}?thumb=true")).StatusCode);
    }

    [Fact]
    public async Task The_list_is_never_stored_and_gives_no_address_for_a_cover_that_is_switched_off()
    {
        using var t = new TestDb();
        await using var host = await NewsCoverHost.StartAsync(t);
        var (author, reader) = (t.AddAdmin("AUTH"), t.AddUser("READER"));
        var off = host.AddPost(author.Id, 1, [1]);
        off.CoverMode = "none"; t.Db.SaveChanges();
        using var api = host.ClientFor(reader);

        using var res = await api.GetAsync("/api/news");

        Assert.True(res.Headers.CacheControl!.NoStore);
        Assert.Null((await res.Content.ReadFromJsonAsync<PagedNewsResult<NewsSummaryDto>>())!.Items.Single().CoverUrl);
    }

    [Fact]
    public async Task A_silent_nas_is_a_missing_picture_and_is_not_remembered()
    {
        using var t = new TestDb();
        await using var host = await NewsCoverHost.StartAsync(t);
        var (author, reader) = (t.AddAdmin("AUTH"), t.AddUser("READER"));
        var post = host.AddPost(author.Id, 1, NewsCoverHost.Photo(900, 500));
        var url = await CoverUrl(host, reader, post.Id) + "&thumb=true";
        using var browser = new HttpClient();

        host.NasDown = true;
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync(url)).StatusCode);
        Assert.Equal(1, host.NasRefused);   // asked once, not again behind the cache
        host.NasDown = false;
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task A_nearly_full_cache_volume_still_shows_the_small_cover()
    {
        using var t = new TestDb();
        await using var host = await NewsCoverHost.StartAsync(t, minFreeMb: 1L << 40);
        var (author, reader) = (t.AddAdmin("AUTH"), t.AddUser("READER"));
        var photo = NewsCoverHost.Photo(1200, 700);
        var post = host.AddPost(author.Id, 1, photo);
        using var browser = new HttpClient();

        using var res = await browser.GetAsync(await CoverUrl(host, reader, post.Id) + "&thumb=true");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("image/webp", res.Content.Headers.ContentType!.MediaType);
        Assert.True((await res.Content.ReadAsByteArrayAsync()).Length < photo.Length);
        Assert.Empty(host.Cached);
    }

    [Fact]
    public async Task Deleting_the_media_removes_its_small_copy()
    {
        using var t = new TestDb();
        await using var host = await NewsCoverHost.StartAsync(t);
        var (author, reader) = (t.AddAdmin("AUTH"), t.AddUser("READER"));
        var post = host.AddPost(author.Id, 1, NewsCoverHost.Photo(900, 500));
        using var browser = new HttpClient();
        (await browser.GetAsync(await CoverUrl(host, reader, post.Id) + "&thumb=true")).EnsureSuccessStatusCode();
        Assert.Contains(host.Cached, f => f.StartsWith("news-cover-"));

        t.Db.NewsPostMedia.RemoveRange(t.Db.NewsPostMedia);
        post.CoverMediaId = null;
        t.Db.NewsComposerMedia.Single().CreatedAt = DateTime.UtcNow.AddDays(-2);
        t.Db.SaveChanges();
        using (var scope = host.Scope())
            Assert.Equal(1, (await host.Service<IPop.Application.News.INewsComposerMediaService>(scope).CleanupAsync(IPop.Application.News.NewsComposerMediaCleanupRequest.Default, default)).Deleted);

        Assert.Empty(host.Cached);   // the original's copy goes with the attachment
    }

    [Fact]
    public void The_small_copy_keeps_transparency_and_orientation_and_fills_the_card_width()
    {
        using var png = new Image<Rgba32>(1600, 900, new Rgba32(200, 30, 30, 255));
        var rnd = new Random(1);
        for (var x = 0; x < 1600; x++) for (var y = 0; y < 450; y++) png[x, y] = new Rgba32((byte)rnd.Next(256), 0, 0, 0);
        var small = NewsCoverThumbnail.Shrink(Bytes(png, (i, s) => i.SaveAsPng(s)));
        using (var copy = Image.Load<Rgba32>(small))
        {
            Assert.Equal((800, 450), (copy.Width, copy.Height));
            Assert.Equal(0, copy[400, 50].A);
            Assert.Equal(255, copy[400, 400].A);
        }

        using var portrait = Image.Load<Rgb24>(NewsCoverHost.Photo(1500, 1000));
        portrait.Metadata.ExifProfile = new ExifProfile();
        portrait.Metadata.ExifProfile.SetValue(ExifTag.Orientation, (ushort)6);   // a phone held upright
        using var turned = Image.Load(NewsCoverThumbnail.Shrink(Bytes(portrait, (i, s) => i.SaveAsJpeg(s))));
        Assert.Equal((800, 1200), (turned.Width, turned.Height));
        Assert.Null(turned.Metadata.ExifProfile);
    }

    [Fact]
    public void Pictures_a_copy_would_spoil_are_served_as_they_are()
    {
        using var first = new Image<Rgba32>(1200, 600, new Rgba32(255, 0, 0));
        using var second = new Image<Rgba32>(1200, 600, new Rgba32(0, 0, 255));
        first.Frames.AddFrame(second.Frames.RootFrame);
        var gif = Bytes(first, (i, s) => i.SaveAsGif(s));
        var moving = Bytes(first, (i, s) => i.SaveAsWebp(s, new WebpEncoder()));
        byte[] broken = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];

        Assert.Same(gif, NewsCoverThumbnail.Shrink(gif));
        Assert.Same(moving, NewsCoverThumbnail.Shrink(moving));
        Assert.Same(broken, NewsCoverThumbnail.Shrink(broken));
        using var dot = new Image<Rgb24>(1, 1);
        var tiny = Bytes(dot, (i, s) => i.SaveAsGif(s));
        Assert.True(NewsCoverThumbnail.Shrink(tiny).Length <= tiny.Length);
    }

    private static byte[] Bytes<T>(Image<T> image, Action<Image<T>, Stream> save) where T : unmanaged, IPixel<T>
    {
        using var ms = new MemoryStream();
        save(image, ms);
        return ms.ToArray();
    }
}
