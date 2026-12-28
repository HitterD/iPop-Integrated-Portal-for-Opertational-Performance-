using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using IPop.Application.Chat;
using IPop.Application.Files;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;
using Xunit.Abstractions;
using static IPop.Tests.ChatNikPrivacyWorld;

namespace IPop.Tests;

/// C2: chat thumbnails and files come from a local copy, over the real chat endpoints. The NAS is a fake that counts.
public sealed class ChatFileCacheTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ipop-chatcache-" + Guid.NewGuid().ToString("N"));
    private readonly ChatNikPrivacyWorld _w = new();
    public void Dispose() { _w.Dispose(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    public class FakeNas : DispatchProxy
    {
        public readonly Dictionary<string, byte[]> Files = [];
        public int Downloads, DelayMs;
        public bool Down;
        protected override object? Invoke(MethodInfo? m, object?[]? a) => m!.Name switch
        {
            "get_HasServiceAccount" => true,
            "get_ServiceServer" => "nas",
            nameof(IFileAccessService.UploadAsServiceAsync) => Upload($"{a![0]}/{a[1]}", (Stream)a[2]!),
            nameof(IFileAccessService.DownloadAsServiceAsync) => Download((string)a![0]!),
            nameof(IFileAccessService.DeleteAsServiceAsync) => Task.FromResult(Files.Remove((string)a![0]!)),
            _ => throw new NotSupportedException(m.Name),
        };
        private async Task Upload(string path, Stream s) { using var ms = new MemoryStream(); await s.CopyToAsync(ms); Files[path] = ms.ToArray(); }
        private async Task<Stream> Download(string path)
        {
            Interlocked.Increment(ref Downloads);
            await Task.Delay(DelayMs);
            return Down ? throw new SynoException("NAS down") : new MemoryStream(Files[path]);
        }
    }

    private readonly IFileAccessService _svc = DispatchProxy.Create<IFileAccessService, FakeNas>();
    private FakeNas Nas => (FakeNas)(object)_svc;

    private ChatFileCache Cache(int minFreeMb = 0) => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Chat:CacheDir"] = _dir, ["Cache:MinFreeMb"] = minFreeMb.ToString() }).Build());
    private string[] Copies() => Directory.Exists(_dir) ? Directory.GetFiles(_dir) : [];

    private async Task<HttpClient> StartAsync(ChatFileCache? cache) => (await _w.StartAsync(configure: b =>
    {
        b.Services.AddSingleton(_svc);
        if (cache is null) return;
        b.Services.AddSingleton(cache);
        b.Services.AddScoped<IChatService>(sp => new ChatService(sp.GetRequiredService<IPopDbContext>(), files: cache));
    })).Client;

    private ChatAttachment Add(Guid messageId, string name = "a.jpg", string mime = "image/jpeg", string? path = null)
    {
        path ??= $"/chat/{Guid.NewGuid():N}_{name}";
        Nas.Files[path] = new byte[1000]; Nas.Files[path + ".thumb.jpg"] = new byte[200];
        var a = new ChatAttachment { Id = Guid.NewGuid(), MessageId = messageId, FileName = name, FileSize = 1000, MimeType = mime,
            SynologyServer = "nas", SynologyPath = path, ThumbnailPath = path + ".thumb.jpg", CreatedAt = DateTime.UtcNow };
        _w.T.Db.ChatAttachments.Add(a); _w.T.Db.SaveChanges();
        return a;
    }

    private static Task<HttpResponseMessage> Get(HttpClient c, ChatAttachment a, string nik, string what = "thumbnail") =>
        c.SendAsync(Req(HttpMethod.Get, $"/api/chat/attachments/{a.Id}/{what}", nik));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ten_people_open_one_picture(bool cached)
    {
        Nas.DelayMs = 154;   // the prod median of this endpoint
        var c = await StartAsync(cached ? Cache() : null);
        var a = Add(_w.Hello.Id);
        await Get(c, a, MeNik);
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 9; i++)
        {
            using var r = await Get(c, a, MeNik);
            Assert.Equal(200, (await r.Content.ReadAsByteArrayAsync()).Length);
            Assert.Equal("image/jpeg", r.Content.Headers.ContentType!.ToString());
            Assert.Equal("max-age=604800, private, immutable", r.Headers.CacheControl!.ToString());
        }
        output.WriteLine($"cached={cached}: {Nas.Downloads} NAS downloads for 10 opens, {sw.Elapsed.TotalMilliseconds / 9:0} ms per repeat");
        Assert.Equal(cached ? 1 : 10, Nas.Downloads);
    }

    [Fact]
    public async Task An_uploaded_picture_shows_without_asking_the_nas_even_when_it_is_down()
    {
        var c = await StartAsync(Cache());
        using var img = new Image<Rgba32>(1200, 800, new Rgba32(30, 120, 80));
        using var png = new MemoryStream(); img.SaveAsPng(png);
        using var form = new MultipartFormDataContent { { new StringContent(_w.Group.Id.ToString()), "roomId" } };
        var file = new ByteArrayContent(png.ToArray()); file.Headers.ContentType = new("image/png");
        form.Add(file, "file", "p.png");
        var req = Req(HttpMethod.Post, "/api/chat/attachments/upload", MeNik); req.Content = form;
        using var up = await c.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, up.StatusCode);
        var a = _w.T.Verify().ChatAttachments.Single(x => x.FileName == "p.png");
        Nas.Down = true;

        using var r = await Get(c, a, MeNik);

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(Nas.Files[a.ThumbnailPath!], await r.Content.ReadAsByteArrayAsync());
        Assert.Equal(0, Nas.Downloads);
    }

    [Fact]
    public async Task Access_is_checked_before_the_copy_is_read()
    {
        var c = await StartAsync(Cache());
        var a = Add(_w.Hello.Id);
        Assert.Equal(HttpStatusCode.OK, (await Get(c, a, MeNik)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Get(c, a, MeNik, "download")).StatusCode);
        Assert.Equal(2, Copies().Length);
        var stranger = _w.T.AddUser("STRANGER");
        var me = _w.T.Db.Users.Single(u => u.Nik == MeNik).Id;

        foreach (var what in new[] { "thumbnail", "download" })
            Assert.Equal(HttpStatusCode.NotFound, (await Get(c, a, stranger.Nik, what)).StatusCode);
        await _w.T.Db.ChatRoomMembers.Where(m => m.UserId == me).ExecuteUpdateAsync(s => s.SetProperty(m => m.LeftAt, DateTime.UtcNow));
        foreach (var what in new[] { "thumbnail", "download" })
            Assert.Equal(HttpStatusCode.NotFound, (await Get(c, a, MeNik, what)).StatusCode);
    }

    [Fact]
    public async Task Deleting_the_message_drops_both_copies_and_a_forwarded_one_still_opens()
    {
        var c = await StartAsync(Cache());
        var mine = _w.T.AddMessage(_w.Group.Id, _w.T.Db.Users.Single(u => u.Nik == MeNik).Id, "mine");
        var a = Add(mine.Id);
        var forwarded = Add(_w.Hello.Id, path: a.SynologyPath);
        await Get(c, a, MeNik); await Get(c, a, MeNik, "download"); await Get(c, forwarded, MeNik);
        Assert.Equal(2, Copies().Length);   // one file, one copy
        Assert.Equal(2, Nas.Downloads);

        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Req(HttpMethod.Delete, $"/api/chat/rooms/{_w.Group.Id}/messages/{mine.Id}", MeNik))).StatusCode);

        Assert.Empty(Copies());
        Assert.Equal(HttpStatusCode.NotFound, (await Get(c, a, MeNik)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Get(c, forwarded, MeNik)).StatusCode);
    }

    [Fact]
    public async Task The_hourly_clean_up_drops_what_is_left_of_deleted_messages_and_files()
    {
        var cache = Cache();
        var recent = Add(_w.Hello.Id); var old = Add(_w.WithPhoto.Id);
        foreach (var a in new[] { recent, old }) await cache.KeepAsync("nas", a.ThumbnailPath!, new byte[200], default);
        var now = DateTime.UtcNow;
        await _w.T.Db.ChatMessages.Where(m => m.Id == _w.Hello.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.IsDeleted, true).SetProperty(m => m.DeletedAt, now));
        await cache.RemoveDeletedSinceAsync(_w.T.Verify(), now.AddHours(-2), default);
        Assert.Single(Copies());

        await _w.T.Db.ChatMessages.Where(m => m.Id == _w.WithPhoto.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.IsDeleted, true).SetProperty(m => m.DeletedAt, now.AddDays(-31)));
        await ChatAttachmentGcWorker.RunOnceAsync(_w.T.Verify(), _svc, _dir, now, NullLogger.Instance, default, cache);
        Assert.Empty(Copies());
        Assert.False(Nas.Files.ContainsKey(old.SynologyPath));
    }

    [Fact]
    public async Task A_nearly_full_volume_gets_no_copies_and_videos_never_do()
    {
        var c = await StartAsync(Cache(minFreeMb: int.MaxValue));
        var a = Add(_w.Hello.Id);
        for (var i = 0; i < 2; i++) Assert.Equal(HttpStatusCode.OK, (await Get(c, a, MeNik)).StatusCode);
        Assert.Empty(Copies());
        Assert.Equal(2, Nas.Downloads);

        var c2 = await StartAsync(Cache());
        Assert.Equal(HttpStatusCode.OK, (await Get(c2, Add(_w.Hello.Id, "v.mp4", "video/mp4"), MeNik, "download")).StatusCode);
        Assert.Empty(Copies());
    }

    [Fact]
    public void All_caches_together_stay_within_the_agreed_space()
    {
        static string Repo([System.Runtime.CompilerServices.CallerFilePath] string here = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));
        var yaml = File.ReadAllText(Path.Combine(Repo(), "deploy", "k8s", "apps", "ipop-base", "config.yaml"));
        Assert.Contains("Chat__CacheDir: \"/data/chat-cache\"", yaml);
        var caps = Regex.Matches(yaml, "^  (\\w+)__CacheMaxMb: \"(\\d+)\"", RegexOptions.Multiline).ToDictionary(m => m.Groups[1].Value, m => int.Parse(m.Groups[2].Value));
        Assert.Equal(3072, caps["Chat"]);
        Assert.InRange(caps.Values.Sum(), 1, 15 * 1024);
    }
}
