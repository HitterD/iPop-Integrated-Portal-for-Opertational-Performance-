using System.Collections.Concurrent;
using System.Data.Common;
using System.Net.Http.Headers;
using System.Text;
using IPop.Api.Endpoints;
using IPop.Application.Attachments;
using IPop.Application.Files;
using IPop.Application.News;
using IPop.Core.Entities;
using IPop.Infrastructure.Attachments;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.News;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace IPop.Tests;

/// The real News endpoints on a loopback port, with the real attachment store and Synology gateway talking to a pretend
/// NAS on 127.0.0.1. Counts requests, SQL commands, detail builds (only a detail reads NewsAudits) and NAS downloads.
internal sealed class NewsCoverHost : IAsyncDisposable
{
    public sealed record Hit(string Path, int Queries, int Details);

    private const string NasFolder = "/ipop/ipop-attachments/news";
    private readonly WebApplication app, nas;
    private readonly string dir;
    public string Url { get; }
    public TestDb Db { get; }
    public List<Hit> Hits { get; } = [];
    public ConcurrentQueue<string> NasDownloads { get; } = [];
    public ConcurrentDictionary<string, byte[]> NasFiles { get; } = [];
    public bool NasDown { get; set; }
    public int NasRefused { get; private set; }
    public string[] Cached => Directory.Exists(Path.Combine(dir, "cache")) ? [.. Directory.GetFiles(Path.Combine(dir, "cache")).Select(f => Path.GetFileName(f))] : [];
    public T Service<T>(IServiceScope scope) where T : notnull => scope.ServiceProvider.GetRequiredService<T>();
    public IServiceScope Scope() => app.Services.CreateScope();

    private NewsCoverHost(TestDb db, WebApplication app, WebApplication nas, string dir)
    { Db = db; this.app = app; this.nas = nas; this.dir = dir; Url = app.Urls.First(); }

    private sealed class Counter : DbCommandInterceptor
    {
        public List<string> Sql { get; } = [];
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r, CancellationToken ct = default)
        { Sql.Add(c.CommandText); return base.ReaderExecutingAsync(c, e, r, ct); }
    }

    private static WebApplicationBuilder Loopback()
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        return b;
    }

    public static async Task<NewsCoverHost> StartAsync(TestDb t, long minFreeMb = 0)
    {
        NewsCoverHost? self = null;
        var nas = Loopback().Build();
        nas.MapPost("/webapi/auth.cgi", () => Results.Json(new { success = true, data = new { sid = "sid" } }));
        nas.MapGet("/webapi/entry.cgi", (string path) =>
        {
            if (self!.NasDown) { self.NasRefused++; return Results.StatusCode(503); }
            self.NasDownloads.Enqueue(path);
            return self.NasFiles.TryGetValue(path, out var bytes) ? Results.Bytes(bytes, "application/octet-stream") : Results.NotFound();
        });
        await nas.StartAsync();

        var dir = Directory.CreateTempSubdirectory("ipop-news-cover-").FullName;
        var counter = new Counter();
        var b = Loopback();
        b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        { ["Synology:spj"] = nas.Urls.First(), ["Attachments:CacheDir"] = Path.Combine(dir, "cache"), ["Cache:MinFreeMb"] = minFreeMb.ToString() });
        b.Services.AddScoped(_ => new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>(t.Options).AddInterceptors(counter).Options));
        b.Services.AddSingleton<ISynologyGateway>(s => new HttpSynologyGateway(new HttpClient(), s.GetRequiredService<IConfiguration>()));
        b.Services.AddSingleton(new AttachmentOptions { Username = "svc", Password = "pw" });
        b.Services.AddSingleton(new AttachmentSession());
        b.Services.AddSingleton<AttachmentFileCache>();
        b.Services.AddScoped<IAttachmentStore, SynologyAttachmentStore>();
        b.Services.AddScoped<INewsService>(s => new NewsService(s.GetRequiredService<IPopDbContext>()));
        b.Services.AddSingleton(new NewsComposerMediaOptions { LocalRoot = dir });
        b.Services.AddScoped<INewsComposerMediaService, NewsComposerMediaService>();
        b.Services.AddDataProtection();
        b.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
        {
            o.MapInboundClaims = false;
            o.TokenValidationParameters = new TokenValidationParameters
            { ValidIssuer = "ipop", ValidAudience = "ipop", IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(AndroidReleaseHost.Key)) };
        });
        b.Services.AddAuthorization();
        var app = b.Build();
        // TestDb is one SQLite connection: one request at a time (which also attributes the SQL to its request).
        var gate = new SemaphoreSlim(1, 1);
        app.Use(async (http, next) =>
        {
            await gate.WaitAsync();
            try
            {
                counter.Sql.Clear();
                await next();
                self!.Hits.Add(new Hit(http.Request.Path, counter.Sql.Count, counter.Sql.Count(q => q.Contains("\"NewsAudits\""))));
            }
            finally { gate.Release(); }
        });
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapNews();
        app.MapNewsComposerMedia();
        await app.StartAsync();
        return self = new NewsCoverHost(t, app, nas, dir);
    }

    public HttpClient ClientFor(User u)
    {
        var claims = new List<System.Security.Claims.Claim> { new("sub", u.Id.ToString()), new("nik", u.Nik) };
        var jwt = new System.IdentityModel.Tokens.Jwt.JwtSecurityToken("ipop", "ipop", claims, null, DateTime.UtcNow.AddMinutes(10),
            new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(AndroidReleaseHost.Key)), SecurityAlgorithms.HmacSha256));
        var c = new HttpClient { BaseAddress = new Uri(Url) };
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().WriteToken(jwt));
        return c;
    }

    /// A published post with a cover whose original sits on the pretend NAS.
    public NewsPost AddPost(Guid authorId, int n, byte[] cover, string contentType = "image/jpeg")
    {
        var now = DateTime.UtcNow.AddMinutes(-n);
        var id = Guid.NewGuid();
        var file = new Attachment { Id = id, StoragePath = $"{NasFolder}/{id:N}", Area = "news", FileName = "c", ContentType = contentType, Size = cover.Length, Sha256 = "00", UploaderId = authorId, CreatedAt = now };
        NasFiles[file.StoragePath] = cover;
        var media = new NewsComposerMedia { Id = Guid.NewGuid(), OwnerId = authorId, Kind = "image", FileName = "c", ContentType = contentType, Size = cover.Length, Sha256 = "00", AttachmentId = file.Id, CreatedAt = now };
        var post = new NewsPost { Id = Guid.NewGuid(), Type = "news", Title = $"Post {n}", Body = "<p>Body</p>", BodyFormat = "html", Status = "published", AuthorId = authorId, PublishedAt = now, CreatedAt = now, UpdatedAt = now, CoverMediaId = media.Id, CoverMode = "manual" };
        Db.Db.AddRange(file, media, post, new NewsPostMedia { NewsPostId = post.Id, MediaId = media.Id, Role = "cover" });
        Db.Db.SaveChanges();
        return post;
    }

    /// A photo-like picture: soft shapes with fine grain, so its JPEG size is in the range of a real camera export.
    public static byte[] Photo(int width = 1920, int height = 1080)
    {
        var rnd = new Random(7);
        using var img = new Image<Rgb24>(width, height);
        img.ProcessPixelRows(rows =>
        {
            for (var y = 0; y < rows.Height; y++)
            {
                var row = rows.GetRowSpan(y);
                for (var x = 0; x < row.Length; x++)
                {
                    var g = rnd.Next(-6, 7);
                    row[x] = new Rgb24((byte)(120 + 90 * Math.Sin(x / 97.0) + g), (byte)(120 + 90 * Math.Cos(y / 61.0) + g), (byte)(120 + 90 * Math.Sin((x + y) / 143.0) + g));
                }
            }
        });
        using var ms = new MemoryStream();
        img.SaveAsJpeg(ms, new SixLabors.ImageSharp.Formats.Jpeg.JpegEncoder { Quality = 90 });
        return ms.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        await app.DisposeAsync();
        await nas.DisposeAsync();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }
}
