using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using IPop.Web.Components.Files;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The approved mockup ipop-files-rejected-save: the preview of the notification, the banner's button and the editor page.
public class KeptEditUiTests
{
    private static readonly Guid Id = Guid.Parse("0d6f8d1e-8f6b-4d0e-9a51-3c1f5a7b9c11");
    private static readonly DateTime Until = new(2027, 1, 28, 5, 0, 0, DateTimeKind.Utc);

    private sealed class Server : HttpMessageHandler
    {
        public KeptEditDto? Item = new(Id, "Plan.docx", "spj", "/home/Plans", "account_changed", "available", Until.AddDays(-30), Until, false, Key: "k");
        public HttpStatusCode Download = HttpStatusCode.OK;
        public TaskCompletionSource? Hold;
        public bool Down;
        public bool OpensFromCopy;
        public string Key = "k";
        public readonly List<string> Calls = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            lock (Calls) Calls.Add($"{req.Method} {path}");
            if (Down) throw new HttpRequestException("offline");
            if (path.EndsWith("/download"))
            {
                if (Hold is { } hold) await hold.Task;
                return new(Download) { Content = new ByteArrayContent([1, 2, 3]) };
            }
            if (path.EndsWith("/downloaded")) return new(HttpStatusCode.NoContent);
            if (path == $"/api/onlyoffice/kept-edits/{Id}") return Item is null ? new(HttpStatusCode.NotFound) : Json(JsonSerializer.Serialize(Item, JsonSerializerOptions.Web));
            if (path == "/api/onlyoffice/kept-edits") return Json(JsonSerializer.Serialize(new[] { Item }, JsonSerializerOptions.Web));
            return Json("""{"serverUrl":"https://docs.example/onlyoffice","document":{"key":" """.TrimEnd() + Key + "\"}" + (OpensFromCopy ? ""","hasUnsavedEdits":true}""" : "}"));
        }
        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private static (BunitContext Ctx, Server Api) New(bool phone = false)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.SetupModule(m => m.Identifier == "import").Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.Setup<bool>("ipop.initOnlyOffice", _ => true).SetResult(true);
        var api = new Server();
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var ph = new PhoneState(ctx.JSInterop.JSRuntime); ph.OnPhoneChanged(phone);
        ctx.Services.AddSingleton(ph);
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        return (ctx, api);
    }

    // ── Preview ──

    [Theory]
    [InlineData("account_changed", "Your NAS account changed before your edits were saved.")]
    [InlineData("signed_out", "Your NAS account was disconnected before your edits were saved.")]
    [InlineData("no_access", "Your NAS account can’t change this file, so your edits weren’t saved.")]
    [InlineData("nas_error", "The NAS didn’t accept the file, so your edits weren’t saved.")]
    public void The_preview_says_why_and_offers_the_copy(string reason, string why)
    {
        var (ctx, api) = New();
        using var _ = ctx;
        api.Item = api.Item! with { Reason = reason, SharedEdit = true };
        var cut = ctx.Render<KeptEditPreview>(p => p.Add(x => x.Id, Id));

        cut.WaitForAssertion(() => Assert.Contains(why, cut.Markup));
        Assert.Contains("The copy also includes edits from others", cut.Markup);
        Assert.Contains("Available until 28 January 2027", cut.Markup);
        Assert.Equal("Download edited copy", cut.Find(".notifs-acts button").TextContent.Trim());
        // Two siblings without a wrapper: the Notifications page puts them in its own grid.
        Assert.Equal(["DIV.nf-dt-m", "ASIDE.nf-dt-s"], cut.Nodes.OfType<AngleSharp.Dom.IElement>().Select(e => $"{e.TagName}.{e.ClassName}"));
        Assert.Contains("SPJ · /home/Plans", cut.Find(".notifs-info").TextContent);
    }

    [Theory]
    [InlineData("expired", "was available until 28 January 2027 and has been removed")]
    [InlineData("missing", "can’t be found, so there is nothing to download. Contact ICT")]
    [InlineData("saved", "Your edits are in the file on the NAS")]
    [InlineData("editing", "Close it, then download your edited copy here")]
    [InlineData(null, "can’t be found")]
    public void The_preview_without_a_copy_has_no_button(string? state, string text)
    {
        var (ctx, api) = New();
        using var _ = ctx;
        api.Item = state is null ? null : api.Item! with { State = state };
        var cut = ctx.Render<KeptEditPreview>(p => p.Add(x => x.Id, Id));
        cut.WaitForAssertion(() => Assert.Contains(text, cut.Markup));
        Assert.Empty(cut.FindAll("button"));
        Assert.DoesNotContain("Available until", cut.Markup);
    }

    [Fact]
    public void The_preview_downloads_fails_and_tries_again()
    {
        var (ctx, api) = New();
        using var _ = ctx;
        var cut = ctx.Render<KeptEditPreview>(p => p.Add(x => x.Id, Id));
        cut.WaitForElement(".notifs-acts button");

        api.Download = HttpStatusCode.ServiceUnavailable;
        cut.Find(".notifs-acts button").Click();
        cut.WaitForAssertion(() => Assert.Contains("The download didn’t finish. Your copy is still available.", cut.Markup));
        Assert.DoesNotContain(api.Calls, c => c.EndsWith("/downloaded"));

        (api.Download, api.Hold) = (HttpStatusCode.OK, new TaskCompletionSource());
        cut.Find(".notifs-acts button").Click();
        cut.WaitForAssertion(() => Assert.True(cut.Find(".notifs-acts button").HasAttribute("disabled")));
        Assert.Contains("Downloading…", cut.Markup);
        api.Hold.SetResult();
        cut.WaitForAssertion(() => Assert.Contains("Downloaded. You can download it again until 28 January 2027.", cut.Markup));
        Assert.Equal("Download again", cut.Find(".notifs-acts button").TextContent.Trim());
        Assert.Contains(api.Calls, c => c.EndsWith("/downloaded"));
    }

    [Fact]
    public void A_copy_that_is_gone_when_downloading_says_so()
    {
        var (ctx, api) = New();
        using var _ = ctx;
        var cut = ctx.Render<KeptEditPreview>(p => p.Add(x => x.Id, Id));
        cut.WaitForElement(".notifs-acts button");
        (api.Download, api.Item) = (HttpStatusCode.Gone, api.Item! with { State = "expired" });
        cut.Find(".notifs-acts button").Click();
        cut.WaitForAssertion(() => Assert.Contains("has been removed", cut.Markup));
        Assert.Empty(cut.FindAll("button"));
    }

    [Fact]
    public void Downloaded_before_is_shown_after_a_reload_and_no_answer_is_not_a_missing_copy()
    {
        var (ctx, api) = New();
        using var _ = ctx;
        api.Item = api.Item! with { DownloadedAt = DateTime.UtcNow };
        var cut = ctx.Render<KeptEditPreview>(p => p.Add(x => x.Id, Id));
        cut.WaitForAssertion(() => Assert.Contains("Downloaded. You can download it again", cut.Markup));

        api.Down = true;
        var offline = ctx.Render<KeptEditPreview>(p => p.Add(x => x.Id, Id));
        offline.WaitForAssertion(() => Assert.Contains("Couldn’t check your copy.", offline.Markup));
        api.Down = false;
        offline.Find("button").Click();
        offline.WaitForAssertion(() => Assert.Contains("Download again", offline.Markup));
    }

    // ── Banner button ──

    [Fact]
    public void The_banner_button_reports_its_states_and_closes_after_a_good_download()
    {
        var (ctx, api) = New();
        using var _ = ctx;
        KeptEditDownloadButton.CloseAfter = TimeSpan.FromMilliseconds(1);
        var states = new List<string>(); var done = 0;
        var cut = ctx.Render<KeptEditDownloadButton>(p => p.Add(x => x.Id, Id)
            .Add(x => x.OnState, EventCallback.Factory.Create<string>(this, s => states.Add(s))).Add(x => x.OnDone, EventCallback.Factory.Create(this, () => done++)));
        Assert.Equal("toast-action", cut.Find("button").ClassName);

        api.Download = HttpStatusCode.ServiceUnavailable;
        cut.Find("button").Click();
        cut.WaitForAssertion(() => Assert.Equal("Try again", cut.Find("button").TextContent.Trim()));
        Assert.Equal(0, done);
        api.Download = HttpStatusCode.OK;
        cut.Find("button").Click();
        cut.WaitForAssertion(() => Assert.Equal(1, done));

        Assert.Equal("Downloaded", cut.Find("button").TextContent.Trim());
        Assert.Equal(["downloading", "failed", "downloading", "done"], states);
    }

    // ── Editor ──

    private static async Task<IRenderedComponent<FileEditor>> EditorAsync(BunitContext ctx, string mode = "")
    {
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("/files/editor?server=spj&path=%2Fhome%2FPlans%2FPlan.docx" + mode);
        var cut = ctx.Render<FileEditor>();
        cut.WaitForAssertion(() => Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "ipop.initOnlyOffice"));
        await cut.InvokeAsync(() => cut.Instance.OnEditorReady());
        return cut;
    }

    private static KeptEditDto Editing(Server api) => api.Item! with { State = "editing" };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_save_shows_not_saved_and_the_strip_instead_of_the_old_download(bool phone)
    {
        var (ctx, api) = New(phone);
        using var _ = ctx;
        var cut = await EditorAsync(ctx);
        Assert.Single(cut.FindAll("header button"), b => b.InnerHtml.Contains("download"));

        await cut.InvokeAsync(() => cut.Instance.OnKeptEdit(Editing(api)));
        await cut.InvokeAsync(() => cut.Instance.OnDocumentStateChange(false));   // ONLYOFFICE says "All changes saved"

        Assert.Contains("Your edits aren’t being saved to the NAS.", cut.Find(".ed-strip").TextContent);
        Assert.DoesNotContain("Saved to NAS", cut.Markup);
        if (!phone) Assert.Equal("Not saved", cut.Find(".ed-status.error").TextContent.Trim());
        Assert.DoesNotContain(cut.FindAll("header button"), b => b.InnerHtml.Contains("download"));

        await cut.InvokeAsync(() => cut.Instance.OnKeptEdit(api.Item! with { State = "saved" }));   // back on the first account, saved
        Assert.Empty(cut.FindAll(".ed-strip"));
    }

    /// Back on the first account after a refusal: the copy stays listed until the document is closed, so no "saved" item comes.
    [Fact]
    public async Task A_good_save_after_a_refusal_shows_saved_again()
    {
        var (ctx, api) = New();
        using var _ = ctx;
        var cut = await EditorAsync(ctx);
        DocumentSaveDto Save(bool saved, string key = "k") => new(key, saved);
        await cut.InvokeAsync(() => cut.Instance.OnKeptEdit(Editing(api)));
        await cut.InvokeAsync(() => cut.Instance.OnDocumentSave(Save(false)));
        await cut.InvokeAsync(() => cut.Instance.OnDocumentSave(Save(true, "k2")));
        Assert.Contains("Not saved", cut.Markup);

        await cut.InvokeAsync(() => cut.Instance.OnDocumentSave(Save(true)));
        Assert.Empty(cut.FindAll(".ed-strip"));
        Assert.Contains("Saved to NAS", cut.Markup);
        Assert.Contains(cut.FindAll("header button"), b => b.TextContent.Contains("Download"));

        await cut.InvokeAsync(() => cut.Instance.OnKeptEdit(Editing(api)));   // refused once more
        Assert.Single(cut.FindAll(".ed-strip"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // while the first document is waiting for its copy
    public async Task Another_document_on_the_same_page_starts_clean(bool closing)
    {
        FileEditor.AskEvery = TimeSpan.FromMilliseconds(20);
        var (ctx, api) = New();
        using var _ = ctx;
        var cut = await EditorAsync(ctx);
        await cut.InvokeAsync(() => cut.Instance.OnKeptEdit(Editing(api)));
        await cut.InvokeAsync(() => cut.Instance.OnDocumentSave(new("k", false)));
        if (closing) { api.Item = Editing(api); cut.Find(".ed-strip button").Click(); }

        api.Key = "k2";
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("/files/editor?server=spj&path=%2Fict%2FOther.docx");
        cut.WaitForAssertion(() => Assert.Equal(2, ctx.JSInterop.Invocations.Count(i => i.Identifier == "ipop.initOnlyOffice")));
        Assert.Contains("Other.docx", cut.Find(".ed-name").TextContent);
        await cut.InvokeAsync(() => cut.Instance.OnEditorReady());
        api.Item = api.Item! with { State = "available", RefusedAt = api.Item.RefusedAt.AddMinutes(1) };
        await Task.Delay(100);   // the copy of the first document is ready now

        Assert.Empty(cut.FindAll(".ed-strip"));
        Assert.DoesNotContain("Your edited copy", cut.Markup);
        Assert.Contains("Saved to NAS", cut.Markup);
    }

    /// ONLYOFFICE opens the kept copy, not the file on the NAS. Saving works again, so there is no strip: only an honest status.
    [Fact]
    public async Task A_document_opened_from_its_copy_is_not_saved_until_it_is_saved()
    {
        var (ctx, api) = New();
        using var _ = ctx;
        api.OpensFromCopy = true;
        var cut = await EditorAsync(ctx);
        await cut.InvokeAsync(() => cut.Instance.OnDocumentStateChange(false));
        Assert.Equal("Not saved", cut.Find(".ed-status.error").TextContent.Trim());
        Assert.Empty(cut.FindAll(".ed-strip"));
        Assert.Contains("Press Save in the editor", cut.Find(".ed-status").GetAttribute("title"));
        await cut.InvokeAsync(() => cut.Instance.OnDocumentSave(new("k", true)));
        Assert.Contains("Saved to NAS", cut.Markup);
    }

    /// Two tabs, one path, two NAS accounts: "/home/Plans/Plan.docx" is another file for each. A good save of one says nothing about the other.
    [Fact]
    public async Task A_save_of_another_document_at_the_same_path_changes_nothing()
    {
        var (ctx, api) = New();
        using var _ = ctx;
        var cut = await EditorAsync(ctx);
        await cut.InvokeAsync(() => cut.Instance.OnKeptEdit(Editing(api)));
        await cut.InvokeAsync(() => cut.Instance.OnDocumentSave(new("other-account", true)));
        await cut.InvokeAsync(() => cut.Instance.OnDocumentSave(new(null, true)));
        Assert.Single(cut.FindAll(".ed-strip"));
        Assert.Equal("Not saved", cut.Find(".ed-status.error").TextContent.Trim());
        Assert.DoesNotContain(cut.FindAll("header button"), b => b.TextContent.Contains("Download"));
    }

    /// After a day the editor asks for a new config; the status follows the document it then shows.
    [Theory]
    [InlineData("k", true)]
    [InlineData("k2", false)]
    public async Task A_refreshed_config_keeps_the_status_only_for_the_same_document(string key, bool notSaved)
    {
        var (ctx, api) = New();
        using var _ = ctx;
        var cut = await EditorAsync(ctx);
        await cut.InvokeAsync(() => cut.Instance.OnKeptEdit(Editing(api)));
        api.Key = key;
        await cut.InvokeAsync(() => cut.Instance.RefreshEditorConfig());
        await cut.InvokeAsync(() => cut.Instance.OnEditorReady());
        Assert.Equal(notSaved, cut.FindAll(".ed-strip").Count == 1);

        await cut.InvokeAsync(() => cut.Instance.OnKeptEdit(Editing(api) with { Key = key }));
        await cut.InvokeAsync(() => cut.Instance.OnDocumentSave(new(key, true)));
        Assert.Contains("Saved to NAS", cut.Markup);
    }

    /// The button used to call a script function that did not exist.
    [Fact]
    public async Task Download_in_the_bar_uses_a_signed_link()
    {
        var (ctx, api) = New();
        using var _ = ctx;
        var cut = await EditorAsync(ctx);
        cut.FindAll("header button").Single(b => b.TextContent.Contains("Download")).Click();
        cut.WaitForAssertion(() => Assert.Contains("POST /api/files/download-ticket", api.Calls));
        Assert.DoesNotContain(ctx.JSInterop.Invocations, i => i.Identifier == "ipop.downloadBlob");
    }

    [Fact]
    public async Task Another_file_or_a_copy_from_before_leaves_the_editor_alone()
    {
        var (ctx, api) = New();
        using var _ = ctx;
        var cut = await EditorAsync(ctx);
        await cut.InvokeAsync(() => cut.Instance.OnKeptEdit(Editing(api) with { Key = "k2" }));
        await cut.InvokeAsync(() => cut.Instance.OnKeptEdit(api.Item!));
        Assert.Empty(cut.FindAll(".ed-strip"));
        Assert.Contains("Saved to NAS", cut.Markup);
    }

    /// The document was opened from an earlier copy: that one must not be handed out as the copy of the last edits.
    [Fact]
    public async Task Closing_waits_for_the_new_copy_and_offers_it()
    {
        FileEditor.AskEvery = TimeSpan.FromMilliseconds(20);
        FileEditor.SlowAfter = TimeSpan.FromMilliseconds(100);
        var (ctx, api) = New();
        using var _ = ctx;
        var cut = await EditorAsync(ctx);
        var refused = Editing(api) with { RefusedAt = api.Item!.RefusedAt.AddMinutes(10) };
        api.Item = api.Item with { RefusedAt = refused.RefusedAt };
        await cut.InvokeAsync(() => cut.Instance.OnKeptEdit(refused));

        // ONLYOFFICE replaces #ipop-onlyoffice-root by an iframe Blazor doesn't know: nothing may be added or removed beside it.
        string[] Beside() => cut.Find("main").Children.Select(e => e.Id ?? e.ClassList[0]).ToArray();
        var before = Beside();
        cut.Find(".ed-strip button").Click();
        Assert.Equal(before, Beside());

        Assert.Contains("Preparing your edited copy…", cut.Markup);
        Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "ipop.destroyOnlyOffice");
        cut.WaitForAssertion(() => Assert.Contains("Your copy isn’t ready yet", cut.Markup));
        api.Item = api.Item with { RefusedAt = refused.RefusedAt.AddSeconds(9) };
        cut.WaitForAssertion(() => Assert.Contains("Your edited copy is ready", cut.Markup));
        Assert.Contains("until 28 January 2027, also from Notifications", cut.Markup);
        cut.Find(".kept .ed-btn.primary").Click();
        cut.WaitForAssertion(() => Assert.Contains("Your edited copy is downloaded", cut.Markup));
    }
}
