using System.Net;
using System.Text;
using IPop.Api.Endpoints;
using IPop.Application.Files;
using IPop.Infrastructure.Files;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// PR #39 re-review: the preview pane's "thumb" ticket is DSM's own small thumbnail, never the file, and only for pictures
/// and PDF. The type is the server's reading of the path; the client's size and mime are never used.
public class FileThumbTests
{
    private static readonly Guid Alice = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly byte[] Original = Enumerable.Repeat((byte)0x61, 3 * 1024 * 1024).ToArray();   // "the file": 3 MB
    private static readonly byte[] Small = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 0xFF, 0xD9];                 // "DSM's thumbnail"

    private sealed class Files : IFileAccessService
    {
        public int Downloads, Thumbs;
        public Task<SynoThumb?> ThumbAsync(Guid u, string s, string p, CancellationToken ct) { Thumbs++; return Task.FromResult<SynoThumb?>(new SynoThumb(Small, "image/jpeg")); }
        public Task<Stream> DownloadAsync(Guid u, string s, string p, CancellationToken ct) { Downloads++; return Task.FromResult<Stream>(new MemoryStream(Original)); }
        public Task<(bool Ok, string? Error)> SetCredentialAsync(Guid u, string s, string n, string p, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SiteConnectResult>> ConnectAllAsync(Guid u, string n, string p, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool Found, CredentialDto? Credential)> GetCredentialAsync(Guid u, string s, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<CredentialDto>> ListCredentialsAsync(Guid u, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearCredentialAsync(Guid u, string s, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListSharesAsync(Guid u, string s, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SynoItem>> ListFolderAsync(Guid u, string s, string p, CancellationToken ct) => throw new NotSupportedException();
        public Task UploadAsync(Guid u, string s, string d, string f, Stream c, CancellationToken ct) => throw new NotSupportedException();
        public Task RenameAsync(Guid u, string s, string p, string n, CancellationToken ct) => throw new NotSupportedException();
        public Task CreateFolderAsync(Guid u, string s, string f, string n, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteAsync(Guid u, string s, string p, CancellationToken ct) => throw new NotSupportedException();
        public Task CopyMoveAsync(Guid u, string s, IEnumerable<string> p, string d, bool r, bool o, CancellationToken ct) => throw new NotSupportedException();
        public Task<SynoShareLink> CreateSharingLinkAsync(Guid u, string s, string p, string? pw, int? e, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SynoShareLink>> ListSharingLinksAsync(Guid u, string s, string? p, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteSharingLinkAsync(Guid u, string s, string i, CancellationToken ct) => throw new NotSupportedException();
        public Task<SynoStorageInfo> GetStorageInfoAsync(Guid u, string s, CancellationToken ct) => throw new NotSupportedException();
        public void DropSession(Guid u, string s) { }
        public void DropAllSessions(Guid u) { }
        public bool HasServiceAccount => false;
        public string? ServiceServer => null;
        public Task<Stream> DownloadAsServiceAsync(string p, CancellationToken ct) => throw new NotSupportedException();
        public Task UploadAsServiceAsync(string d, string f, Stream c, CancellationToken ct) => throw new NotSupportedException();
    }

    private static async Task<(int Status, byte[] Body, string? Type)> Run(IResult result)
    {
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        var body = new MemoryStream();
        http.Response.Body = body;
        await result.ExecuteAsync(http);
        return (http.Response.StatusCode, body.ToArray(), http.Response.ContentType);
    }

    [Theory]
    [InlineData("/s/Rack SPJ.jpg")]
    [InlineData("/s/Evidence uptime November.pdf")]
    [InlineData("/s/scan.PNG")]
    public async Task A_thumb_ticket_returns_DSMs_small_thumbnail_and_never_the_file(string path)
    {
        var files = new Files();
        // The client claims a tiny size; it is not used for anything.
        var grant = new FileTicketEndpoints.Grant('t', Alice, "spj", path, 1, 1_767_000_000);
        var (status, body, type) = await Run(await FileTicketEndpoints.ServeThumbAsync(files, grant, new DefaultHttpContext(), default));
        Assert.Equal(200, status);
        Assert.Equal(Small, body);
        Assert.NotEqual(Original.Length, body.Length);
        Assert.StartsWith("image/", type);
        Assert.Equal(0, files.Downloads);   // the original is never read
        Assert.Equal(1, files.Thumbs);
    }

    [Theory]
    [InlineData("/s/KPI.xlsx")]
    [InlineData("/s/KPI.xls")]
    [InlineData("/s/data.csv")]
    [InlineData("/s/SOP.docx")]
    [InlineData("/s/page.html")]
    [InlineData("/s/logo.svg")]
    [InlineData("/s/backup.zip")]
    public async Task A_thumb_ticket_refuses_anything_but_pictures_and_pdf(string path)
    {
        Assert.Null(FileTicketEndpoints.ThumbMime(path));   // no ticket is even issued (415)
        var files = new Files();
        var grant = new FileTicketEndpoints.Grant('t', Alice, "spj", path, 999_999_999, 0);
        var (status, body, _) = await Run(await FileTicketEndpoints.ServeThumbAsync(files, grant, new DefaultHttpContext(), default));
        Assert.Equal(404, status);
        Assert.True(body.Length < 100, "only a short JSON error, never file bytes");
        Assert.Equal((0, 0), (files.Downloads, files.Thumbs));
    }

    private sealed class Dsm(HttpResponseMessage answer) : HttpMessageHandler
    {
        public readonly List<string> Urls = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Urls.Add(Uri.UnescapeDataString(req.RequestUri!.ToString()));
            return Task.FromResult(answer);
        }
    }

    private static HttpResponseMessage Image(byte[] bytes, string type = "image/jpeg")
    {
        var m = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        m.Content.Headers.ContentType = new(type);
        return m;
    }

    [Fact]
    public async Task The_gateway_asks_DSM_for_its_thumbnail_and_refuses_anything_that_is_not_one()
    {
        var cfg = new ConfigurationBuilder().Build();
        var ok = new Dsm(Image(Small));
        var thumb = await new HttpSynologyGateway(new HttpClient(ok), cfg).GetThumbAsync("spj", "sid", "/s/a.jpg", default);
        Assert.Equal(Small, thumb!.Bytes);
        Assert.Contains("api=SYNO.FileStation.Thumb", ok.Urls.Single());
        Assert.Contains("size=medium", ok.Urls.Single());
        Assert.DoesNotContain("FileStation.Download", ok.Urls.Single());

        // A "thumbnail" as big as a file is not a thumbnail.
        Assert.Null(await new HttpSynologyGateway(new HttpClient(new Dsm(Image(Original))), cfg).GetThumbAsync("spj", "sid", "/s/a.jpg", default));
        // DSM has none for this file (JSON error): no thumbnail, the pane shows the type icon.
        var none = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"success":false,"error":{"code":599}}""", Encoding.UTF8, "application/json") };
        Assert.Null(await new HttpSynologyGateway(new HttpClient(new Dsm(none)), cfg).GetThumbAsync("spj", "sid", "/s/a.pdf", default));
        // Anything that is not a picture is never passed on.
        Assert.Null(await new HttpSynologyGateway(new HttpClient(new Dsm(Image(Small, "application/octet-stream"))), cfg).GetThumbAsync("spj", "sid", "/s/a.pdf", default));
    }
}
