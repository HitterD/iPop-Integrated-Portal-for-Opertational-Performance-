using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using IPop.Api.Endpoints;
using IPop.Application.Chat;
using IPop.Web.Components;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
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
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddSingleton(new ConfirmService());
        ctx.Services.AddSingleton(new OverlayStack());
        ctx.Services.AddSingleton(phone);
        ctx.Services.AddSingleton(new TabPrefsState(auth));
        ctx.Services.AddSingleton(new ChristmasPrefsState(auth, ctx.JSInterop.JSRuntime));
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
}
