using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Web.Components.Mail;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// "Attach from NAS" in Mail (BIGIS 819): a NAS that does not answer must never look like an empty folder or
/// show an old listing, and it must read differently from "not signed in" and "no access".
public sealed class MailNasPickerTests
{
    /// <summary>A stand-in for /api/files: each site answers as told, and every request is noted.</summary>
    private sealed class Api : HttpMessageHandler
    {
        public Dictionary<string, Func<Task<HttpResponseMessage>>> Sites { get; } = [];
        public List<string> Attached { get; } = [];
        public HashSet<string> AttachFails { get; } = [];

        public void Up(string site, params string[] shares) => Sites[site] = () => Ok(shares);
        public void Down(string site) => Fail(site, HttpStatusCode.BadGateway, "synology_error", "unreachable");
        public void Fail(string site, HttpStatusCode status, string code, string reason, string message = "x") =>
            Sites[site] = () => Task.FromResult(new HttpResponseMessage(status) { Content = JsonContent.Create(new { code, reason, message }) });
        public static Task<HttpResponseMessage> Ok(object body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.Method == HttpMethod.Post)
            {
                var body = await req.Content!.ReadFromJsonAsync<AttachBody>(ct);
                var path = body!.Paths[0];
                Attached.Add($"{body.Server}:{path}");
                if (AttachFails.Contains(body.Server))
                    return new(HttpStatusCode.BadGateway) { Content = JsonContent.Create(new { code = "synology_error", message = "The NAS didn't answer." }) };
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { new { id = Guid.NewGuid(), fileName = path, sizeBytes = 1 } }) };
            }
            var query = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query);
            var site = query["server"]!;
            if (query["path"] is { } folder)
                return await Ok(folder == "/empty" ? Array.Empty<object>()
                    : new object[] { new { path = $"{folder}/{site}.txt", name = $"{site}.txt", isDir = false, size = 3, mtime = 0 } });
            return await Sites[site]();
        }

        private sealed record AttachBody(string Server, string[] Paths);
    }

    private static (BunitContext Ctx, Api Api, ToastService Toasts) Context()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var api = new Api();
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        var toasts = new ToastService();
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(new MailService(auth, http));
        ctx.Services.AddSingleton(toasts);
        api.Up("spj", "sja");
        return (ctx, api, toasts);
    }

    private static IRenderedComponent<SynologyFilePickerDialog> Open(BunitContext ctx) =>
        ctx.Render<SynologyFilePickerDialog>(p => p.Add(x => x.IsOpen, true));

    private static void Site(IRenderedComponent<SynologyFilePickerDialog> cut, string label) =>
        cut.FindAll(".syno-picker-body .admin-tab").Single(b => b.TextContent.Trim().StartsWith(label)).Click();

    private static void Item(IRenderedComponent<SynologyFilePickerDialog> cut, string name) =>
        cut.FindAll(".syno-file-item").Single(e => e.QuerySelector(".name")!.TextContent == name).Click();

    private static void Button(IRenderedComponent<SynologyFilePickerDialog> cut, string text) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == text).Click();

    private static void Reopen(IRenderedComponent<SynologyFilePickerDialog> cut)
    {
        cut.Render(p => p.Add(x => x.IsOpen, false));
        cut.Render(p => p.Add(x => x.IsOpen, true));
    }

    [Fact]
    public void A_NAS_that_does_not_answer_says_so_and_Try_again_lists_it()
    {
        var (ctx, api, _) = Context(); using var _c = ctx;
        api.Down("spj");
        var cut = Open(ctx);

        cut.WaitForAssertion(() => Assert.Contains("SPJ isn't answering", cut.Markup.Replace("&#x27;", "'")));
        Assert.DoesNotContain("No shared folders found", cut.Markup);
        Assert.DoesNotContain("Folder is empty", cut.Markup);
        Assert.Empty(cut.FindAll(".syno-file-item"));

        api.Up("spj", "sja");
        Button(cut, "Try again");
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".syno-file-item")));
    }

    [Fact]
    public void Reopening_never_shows_the_listing_from_before_the_NAS_went_down()
    {
        var (ctx, api, _) = Context(); using var _c = ctx;
        var cut = Open(ctx);
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".syno-file-item")));

        api.Down("spj");
        Reopen(cut);

        cut.WaitForAssertion(() => Assert.Contains("isn", cut.Find(".syno-picker-body h2").TextContent));
        Assert.Empty(cut.FindAll(".syno-file-item"));
    }

    [Fact]
    public void A_folder_that_is_really_empty_still_reads_empty()
    {
        var (ctx, api, _) = Context(); using var _c = ctx;
        api.Up("spj", "empty");
        var cut = Open(ctx);
        cut.WaitForAssertion(() => Item(cut, "empty"));
        cut.WaitForAssertion(() => Assert.Contains("Folder is empty.", cut.Markup));
        Assert.Empty(cut.FindAll(".syno-picker-body h2"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "synology_credential_required", "no_credential", "x", "Sign in to SPJ", true)]
    [InlineData(HttpStatusCode.Unauthorized, "synology_credential_required", "bad_credentials", "x", "SPJ didn't accept your password", true)]
    [InlineData(HttpStatusCode.BadGateway, "synology_error", "nas_error", "Synology error 105", "You don't have access to this folder", false)]
    [InlineData(HttpStatusCode.BadGateway, "synology_error", "nas_error", "Synology error 407", "You don't have access to this folder", false)]
    [InlineData(HttpStatusCode.BadGateway, "synology_error", "nas_error", "Synology error 100", "SPJ returned an error", true)]
    [InlineData(HttpStatusCode.BadGateway, "synology_error", "ip_blocked", "x", "SPJ has blocked iPop", false)]
    [InlineData(HttpStatusCode.Forbidden, "", "", "x", "You don't have access to iPop Files", false)]
    [InlineData(HttpStatusCode.InternalServerError, "", "", "x", "Couldn't check SPJ", true)]
    public void Each_cause_has_its_own_message(HttpStatusCode status, string code, string reason, string message, string heading, bool retry)
    {
        var (ctx, api, _) = Context(); using var _c = ctx;
        api.Fail("spj", status, code, reason, message);
        var cut = Open(ctx);

        cut.WaitForAssertion(() => Assert.Equal(heading, cut.Find(".syno-picker-body h2").TextContent));
        Assert.Equal(retry, cut.FindAll("button").Any(b => b.TextContent.Trim() == "Try again"));
        Assert.DoesNotContain("No shared folders found", cut.Markup);
    }

    [Fact]
    public void Picked_files_stay_picked_across_sites_and_a_failed_one_stays_after_attaching()
    {
        var (ctx, api, toasts) = Context(); using var _c = ctx;
        api.Up("krw", "plant");
        api.Down("jtb");
        var cut = Open(ctx);
        cut.WaitForAssertion(() => Item(cut, "sja"));
        cut.WaitForAssertion(() => Item(cut, "spj.txt"));

        Site(cut, "JTB");
        cut.WaitForAssertion(() => Assert.Equal("JTB isn't answering", cut.Find(".syno-picker-body h2").TextContent));
        Assert.Contains("1 file(s) selected", cut.Markup);

        Site(cut, "KRW");
        cut.WaitForAssertion(() => Item(cut, "plant"));
        cut.WaitForAssertion(() => Item(cut, "krw.txt"));
        Assert.Contains("2 file(s) selected (SPJ 1, KRW 1)", cut.Markup);

        api.AttachFails.Add("spj");
        Button(cut, "Attach Selected");
        cut.WaitForAssertion(() => Assert.Equal(["spj:/sja/spj.txt", "krw:/plant/krw.txt"], api.Attached));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".syno-picker-dialog"))); // something attached: closed

        Reopen(cut);
        cut.WaitForAssertion(() => Assert.Contains("1 file(s) selected (SPJ 1)", cut.Markup));

        Button(cut, "Clear");
        Assert.Contains("0 file(s) selected", cut.Markup);
    }

    [Fact]
    public async Task A_late_answer_from_a_slow_NAS_does_not_replace_the_site_now_shown()
    {
        var (ctx, api, _) = Context(); using var _c = ctx;
        var slow = new TaskCompletionSource<HttpResponseMessage>();
        api.Sites["spj"] = () => slow.Task;
        api.Up("krw", "plant");
        var cut = Open(ctx);

        Site(cut, "KRW");
        cut.WaitForAssertion(() => Assert.Contains("plant", cut.Markup));
        await cut.InvokeAsync(() => slow.SetResult(new HttpResponseMessage(HttpStatusCode.BadGateway)));
        await Task.Delay(500); // the late answer is handled off the renderer before it reaches the dialog

        Assert.Contains("plant", cut.Markup);
        Assert.Empty(cut.FindAll(".syno-picker-body h2"));
    }
}
