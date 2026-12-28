using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Bunit;
using IPop.Api.Endpoints;
using IPop.Application.Chat;
using IPop.Application.Files;
using IPop.Core.Entities;
using IPop.Web.Components;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace IPop.Tests;

[Collection("AvatarPhotos")]
public class ChristmasAndViewerTests
{
    private sealed class Api : HttpMessageHandler
    {
        public List<(string Method, string Path, string Body)> Requests = [];
        public string? SavedXmas;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.PathAndQuery;
            var body = r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct);
            Requests.Add((r.Method.Method, path, body));
            if (path == "/api/me/ui-prefs/xmas" && r.Method == HttpMethod.Get)
                return SavedXmas is null
                    ? new(HttpStatusCode.NoContent)
                    : new(HttpStatusCode.OK) { Content = JsonContent.Create(SavedXmas) };
            if (path == "/api/me/ui-prefs/xmas" && r.Method == HttpMethod.Put)
                return new(HttpStatusCode.NoContent);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new DirectoryEmployeeDto("XM-NIK", "Laras Senja", "Staff", "Produksi", "prd", "Hall 2", "sja", "Nara", "laras@example.test", "1204", null, "on", []))
            };
        }
    }

    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static BunitContext CreateWebContext(bool isPhone = false, Api? api = null)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = api is null
            ? new HttpClient { BaseAddress = new Uri("http://localhost/") }
            : new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        var phone = new PhoneState(ctx.JSInterop.JSRuntime);
        phone.OnPhoneChanged(isPhone);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(new ChatState(auth, http));
        ctx.Services.AddSingleton(new ChatAttachments(auth, http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(new MediaStream(auth, http));
        var toasts = new ToastService();
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(new ConfirmService());
        ctx.Services.AddSingleton(new OverlayStack());
        ctx.Services.AddSingleton(phone);
        ctx.Services.AddSingleton(new TabPrefsState(auth));
        ctx.Services.AddSingleton(new ChristmasPrefsState(auth, ctx.JSInterop.JSRuntime, toasts));
        ctx.Services.AddSingleton(new NotificationSettingsState());
        return ctx;
    }

    [Fact]
    public async Task UiPrefs_Xmas_SupportsOnOffOptOut_PerUser_AndRejectsInvalid()
    {
        using var t = new TestDb();
        var u1 = t.AddUser("XM1");
        var u2 = t.AddUser("XM2");

        Assert.Equal(204, (await UiPrefsEndpoints.GetAsync(t.Db, u1.Id, "xmas", false, default)).Status);
        Assert.Equal(400, await UiPrefsEndpoints.PutAsync(t.Db, u1.Id, "xmas", J("\"maybe\""), false, default));
        Assert.Equal(400, await UiPrefsEndpoints.PutAsync(t.Db, u1.Id, "xmas", J("false"), false, default));

        Assert.Equal(204, await UiPrefsEndpoints.PutAsync(t.Db, u1.Id, "xmas", J("\"off\""), false, default));
        var (s1, j1) = await UiPrefsEndpoints.GetAsync(t.Verify(), u1.Id, "xmas", false, default);
        Assert.Equal(200, s1);
        Assert.Equal("\"off\"", j1);

        var (s2, _) = await UiPrefsEndpoints.GetAsync(t.Verify(), u2.Id, "xmas", false, default);
        Assert.Equal(204, s2);
    }

    [Fact]
    public void VideoPosterMaxEdge_ProducesSharp1280pPosterUnderMaxPosterBytes()
    {
        Assert.Equal(1280, ChatEndpoints.VideoPosterMaxEdge);
        using var img = new Image<Rgba32>(1920, 1080, new Rgba32(24, 64, 48));
        using var src = new MemoryStream();
        img.SaveAsPng(src);
        src.Position = 0;

        Assert.Equal(ChatEndpoints.ThumbResult.Ok,
            ChatEndpoints.TryCreateThumbnail(src, ChatEndpoints.VideoPosterMaxEdge, out var poster, out var w, out var h));
        Assert.Equal((1920, 1080), (w, h));
        Assert.NotNull(poster);
        Assert.True(poster!.Length <= ChatEndpoints.MaxPosterBytes);
        using var decoded = Image.Load(poster);
        Assert.Equal((1280, 720), (decoded.Width, decoded.Height));
    }

    [Fact]
    public async Task AttachmentViewer_Image_RendersActualSizeButton_AndPixelPill()
    {
        using var ctx = CreateWebContext();
        ctx.JSInterop.Setup<ChatAttachments.BlobResult?>("ipop.authBlob2", _ => true)
            .SetResult(new ChatAttachments.BlobResult { Url = "blob:tall-shot", Type = "image/png", Size = 353_000, Status = 200 });
        ctx.JSInterop.Setup<AttachmentViewer.ImageZoomState?>("ipopImageZoom.bind", _ => true)
            .SetResult(new AttachmentViewer.ImageZoomState(0.20, 0.20, 1170, 2532, 234, 506, 20, true, false, false));

        var att = new AttachmentDto(Guid.NewGuid(), "tall-shot.png", 353_000, "image/png", null, 1170, 2532);
        var cut = ctx.Render<AttachmentViewer>(p => p.Add(x => x.Attachment, att));

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".av-px")));
        var actualBtn = cut.Find("button.lb-actual");
        Assert.Contains("Ukuran asli", actualBtn.TextContent);
        Assert.Contains("20%", cut.Find(".av-zoomlbl").TextContent);
        Assert.Contains("pas layar", cut.Find(".av-zoomlbl").TextContent);
        var pxPill = cut.Find(".av-px");
        Assert.Contains("1170", pxPill.TextContent);
        Assert.Contains("2532", pxPill.TextContent);

        await cut.InvokeAsync(() => cut.Instance.OnImageZoomState(
            new AttachmentViewer.ImageZoomState(1.0, 0.20, 1170, 2532, 1170, 2532, 100, false, true, true)));
        Assert.Contains("Pas layar", cut.Find("button.lb-actual").TextContent);
        Assert.Contains("100%", cut.Find(".av-zoomlbl").TextContent);
        Assert.Contains("ukuran asli", cut.Find(".av-px").TextContent);
    }

    [Fact]
    public void AccountSheet_RendersChristmasThemeSwitch_AndPersistsOptOut()
    {
        var api = new Api();
        using var ctx = CreateWebContext(isPhone: false, api: api);
        var cut = ctx.Render<AccountSheet>(p => p.Add(x => x.IsOpen, true));

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("button[aria-label='Christmas theme']")));
        var sw = cut.Find("button[aria-label='Christmas theme']");
        Assert.Equal("true", sw.GetAttribute("aria-checked"));

        sw.Click();
        cut.WaitForAssertion(() => Assert.Equal("false", cut.Find("button[aria-label='Christmas theme']").GetAttribute("aria-checked")));
        Assert.Contains(api.Requests, r => r.Method == "PUT" && r.Path == "/api/me/ui-prefs/xmas" && r.Body.Contains("\"off\""));
    }

    [Fact]
    public void SettingsPhone_RendersChristmasThemeSwitch_AndPersistsOptOut()
    {
        var api = new Api();
        using var ctx = CreateWebContext(isPhone: true, api: api);
        var cut = ctx.Render<SettingsPhone>();

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("button[aria-label='Christmas theme']")));
        var sw = cut.Find("button[aria-label='Christmas theme']");
        Assert.Equal("true", sw.GetAttribute("aria-checked"));

        sw.Click();
        cut.WaitForAssertion(() => Assert.Equal("false", cut.Find("button[aria-label='Christmas theme']").GetAttribute("aria-checked")));
        Assert.Contains(api.Requests, r => r.Method == "PUT" && r.Path == "/api/me/ui-prefs/xmas" && r.Body.Contains("\"off\""));
    }

    private sealed class LocalTestEnv(string root) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "IPop.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = root;
        public string EnvironmentName { get; set; } = "Test";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = root;
    }

    private sealed class LocalOnlyFileAccess : IFileAccessService
    {
        public bool HasServiceAccount => false;
        public string? ServiceServer => null;
        public Task UploadAsync(Guid u, string s, string d, string f, Stream c, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool Ok, string? Error)> SetCredentialAsync(Guid u, string s, string un, string pw, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool Found, CredentialDto? Credential)> GetCredentialAsync(Guid u, string s, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<CredentialDto>> ListCredentialsAsync(Guid u, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearCredentialAsync(Guid u, string s, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListSharesAsync(Guid u, string s, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SynoItem>> ListFolderAsync(Guid u, string s, string p, CancellationToken ct) => throw new NotSupportedException();
        public Task<Stream> DownloadAsync(Guid u, string s, string p, CancellationToken ct) => throw new NotSupportedException();
        public Task RenameAsync(Guid u, string s, string p, string n, CancellationToken ct) => throw new NotSupportedException();
        public Task CreateFolderAsync(Guid u, string s, string fp, string n, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteAsync(Guid u, string s, string p, CancellationToken ct) => throw new NotSupportedException();
        public Task CopyMoveAsync(Guid u, string s, IEnumerable<string> ps, string dd, bool rs, bool ow, CancellationToken ct) => throw new NotSupportedException();
        public Task<SynoShareLink> CreateSharingLinkAsync(Guid u, string s, string p, string? pw, int? ed, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SynoShareLink>> ListSharingLinksAsync(Guid u, string s, string? p, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteSharingLinkAsync(Guid u, string s, string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<SynoStorageInfo> GetStorageInfoAsync(Guid u, string s, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SiteConnectResult>> ConnectAllAsync(Guid u, string un, string pw, CancellationToken ct) => throw new NotSupportedException();
        public void DropSession(Guid u, string s) { }
        public void DropAllSessions(Guid u) { }
        public Task<Stream> DownloadAsServiceAsync(string p, CancellationToken ct) => throw new NotSupportedException();
        public Task UploadAsServiceAsync(string d, string f, Stream c, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task BackfillVideoMetadata_Uses1280VideoPosterLimit_Not640()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ipop-xm-vid-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(root);
        try
        {
            using var t = new TestDb();
            var user = t.AddUser("XV1");
            var room = t.AddRoom("dm");
            t.AddMember(room.Id, user.Id);
            var msg = t.AddMessage(room.Id, user.Id, "video");
            var attId = Guid.NewGuid();
            var vidRel = $"chat-files/{room.Id:N}/{attId:N}_clip.mp4";
            System.IO.Directory.CreateDirectory(Path.Combine(root, $"chat-files/{room.Id:N}"));
            await File.WriteAllBytesAsync(Path.Combine(root, vidRel), [0, 1, 2, 3]);
            t.Db.ChatAttachments.Add(new IPop.Core.Entities.ChatAttachment
            {
                Id = attId, MessageId = msg.Id, FileName = "clip.mp4", FileSize = 4,
                MimeType = "video/mp4", SynologyServer = "local", SynologyPath = vidRel, CreatedAt = DateTime.UtcNow,
            });
            await t.Db.SaveChangesAsync();

            using var posterImg = new Image<Rgba32>(1920, 1080, new Rgba32(18, 60, 44));
            using var posterMs = new MemoryStream();
            posterImg.SaveAsJpeg(posterMs);
            var posterBytes = posterMs.ToArray();

            using var multipart = new MultipartFormDataContent("b");
            multipart.Add(new StringContent("1920"), "width");
            multipart.Add(new StringContent("1080"), "height");
            multipart.Add(new StringContent("5.2"), "durationSeconds");
            var part = new ByteArrayContent(posterBytes);
            part.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
            multipart.Add(part, "poster", "poster.jpg");
            var reqBody = new MemoryStream();
            await multipart.CopyToAsync(reqBody);
            reqBody.Position = 0;

            var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            var http = new DefaultHttpContext { RequestServices = services };
            http.Response.Body = new MemoryStream();
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("nik", user.Nik)], "test"));
            http.Request.Body = reqBody;
            http.Request.ContentType = multipart.Headers.ContentType!.ToString();
            http.Request.ContentLength = reqBody.Length;

            var res = await ChatEndpoints.BackfillVideoMetadataAsync(
                attId, http, t.Verify(), new LocalOnlyFileAccess(), new LocalTestEnv(root), default);
            await res.ExecuteAsync(http);
            Assert.Equal(200, http.Response.StatusCode);

            var saved = t.Verify().ChatAttachments.Single(a => a.Id == attId);
            Assert.NotNull(saved.ThumbnailPath);
            using var savedPoster = Image.Load(Path.Combine(root, saved.ThumbnailPath!));
            Assert.Equal((1280, 720), (savedPoster.Width, savedPoster.Height));
        }
        finally
        {
            try { System.IO.Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task BackfillThumbnail_Uses960ImageLimit_Not640()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ipop-xm-img-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(root);
        try
        {
            using var t = new TestDb();
            var user = t.AddUser("XI1");
            var room = t.AddRoom("dm");
            t.AddMember(room.Id, user.Id);
            var msg = t.AddMessage(room.Id, user.Id, "photo");
            var attId = Guid.NewGuid();
            var imgRel = $"chat-files/{room.Id:N}/{attId:N}_photo.png";
            System.IO.Directory.CreateDirectory(Path.Combine(root, $"chat-files/{room.Id:N}"));
            using (var srcImg = new Image<Rgba32>(2000, 1500, new Rgba32(12, 40, 88)))
                await srcImg.SaveAsPngAsync(Path.Combine(root, imgRel));

            var att = new IPop.Core.Entities.ChatAttachment
            {
                Id = attId, MessageId = msg.Id, FileName = "photo.png", FileSize = 1024,
                MimeType = "image/png", SynologyServer = "local", SynologyPath = imgRel, CreatedAt = DateTime.UtcNow,
            };
            t.Db.ChatAttachments.Add(att);
            await t.Db.SaveChangesAsync();

            var ok = await ChatEndpoints.TryBackfillThumbnailAsync(
                t.Verify(), new LocalOnlyFileAccess(), new LocalTestEnv(root), att, default);
            Assert.True(ok);
            Assert.NotNull(att.ThumbnailPath);
            using var thumbImg = Image.Load(Path.Combine(root, att.ThumbnailPath!));
            Assert.Equal((960, 720), (thumbImg.Width, thumbImg.Height));
        }
        finally
        {
            try { System.IO.Directory.Delete(root, true); } catch { }
        }
    }

    private sealed class ControlledApi(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => handler(request, ct);
    }

    [Fact]
    public async Task ChristmasPrefsState_LoadAsync_DoesNotOverwrite_InFlightLocalToggleOrSignOut()
    {
        var getStarted = new TaskCompletionSource<bool>();
        var getGate = new TaskCompletionSource<HttpResponseMessage>();
        var api = new ControlledApi(async (r, ct) =>
        {
            if (r.RequestUri!.PathAndQuery == "/api/me/ui-prefs/xmas" && r.Method == HttpMethod.Get)
            {
                getStarted.TrySetResult(true);
                return await getGate.Task.WaitAsync(ct);
            }
            if (r.Method == HttpMethod.Put)
                return new(HttpStatusCode.NoContent);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new DirectoryEmployeeDto("XM-R", "Test", "Staff", "IT", "it", "HO", "ho", "Mgr", "t@e.com", "1", null, "on", []))
            };
        });

        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        var toasts = new ToastService();
        var prefs = new ChristmasPrefsState(auth, ctx.JSInterop.JSRuntime, toasts);

        var loadTask = prefs.LoadAsync();
        await getStarted.Task;
        Assert.True(await prefs.SetEnabledAsync(false));
        Assert.False(prefs.Enabled);

        getGate.SetResult(new(HttpStatusCode.OK) { Content = JsonContent.Create("on") });
        await loadTask;
        Assert.False(prefs.Enabled);

        // Sign-out resets state even if a concurrent GET resolves later with "off".
        var getStarted2 = new TaskCompletionSource<bool>();
        var getGate2 = new TaskCompletionSource<HttpResponseMessage>();
        var api2 = new ControlledApi(async (r, ct) =>
        {
            if (r.RequestUri!.PathAndQuery == "/api/me/ui-prefs/xmas" && r.Method == HttpMethod.Get)
            {
                getStarted2.TrySetResult(true);
                return await getGate2.Task.WaitAsync(ct);
            }
            return new(HttpStatusCode.OK);
        });
        var auth2 = new AuthState(new HttpClient(api2) { BaseAddress = new Uri("http://localhost/") }, ctx.JSInterop.JSRuntime);
        var prefs2 = new ChristmasPrefsState(auth2, ctx.JSInterop.JSRuntime, toasts);
        var load2 = prefs2.LoadAsync();
        await getStarted2.Task;
        prefs2.ResetOnSignOut();
        getGate2.SetResult(new(HttpStatusCode.OK) { Content = JsonContent.Create("off") });
        await load2;
        Assert.True(prefs2.Enabled);
    }

    [Fact]
    public async Task ChristmasPrefsState_SetEnabledAsync_RevertsAndShowsErrorToast_WhenPutFails()
    {
        var failMode = "500";
        var api = new ControlledApi((r, _) =>
        {
            if (r.Method == HttpMethod.Put && failMode == "500")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            if (r.Method == HttpMethod.Put && failMode == "throw")
                throw new HttpRequestException("offline");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });

        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        var toastCount = 0;
        var toasts = new ToastService();
        toasts.Changed += () => toastCount++;
        var prefs = new ChristmasPrefsState(auth, ctx.JSInterop.JSRuntime, toasts);

        Assert.True(prefs.Enabled);
        Assert.False(await prefs.SetEnabledAsync(false));
        Assert.True(prefs.Enabled);
        Assert.Contains(toasts.Active, t => t.Kind == ToastKind.Error && t.Message.Contains("Christmas theme"));

        failMode = "throw";
        Assert.False(await prefs.SetEnabledAsync(false));
        Assert.True(prefs.Enabled);
        Assert.True(toastCount >= 2);
    }

    [Fact]
    public async Task ChristmasPrefsState_NewerToggleWins_WhenEarlierPutFails()
    {
        var firstPutStarted = new TaskCompletionSource<bool>();
        var firstPutGate = new TaskCompletionSource<HttpResponseMessage>();
        var puts = 0;
        var api = new ControlledApi(async (r, ct) =>
        {
            if (r.Method == HttpMethod.Put)
            {
                var n = Interlocked.Increment(ref puts);
                if (n == 1)
                {
                    firstPutStarted.TrySetResult(true);
                    return await firstPutGate.Task.WaitAsync(ct);
                }
                return new(HttpStatusCode.NoContent);
            }
            return new(HttpStatusCode.OK);
        });

        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        var toasts = new ToastService();
        var prefs = new ChristmasPrefsState(auth, ctx.JSInterop.JSRuntime, toasts);

        var t1 = prefs.SetEnabledAsync(false);
        await firstPutStarted.Task;
        var t2 = prefs.SetEnabledAsync(true);
        Assert.True(prefs.Enabled);

        firstPutGate.SetResult(new(HttpStatusCode.InternalServerError));
        Assert.False(await t1);
        Assert.True(await t2);
        Assert.True(prefs.Enabled);
        Assert.Empty(toasts.Active);
    }
}
