using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Application.News;
using IPop.Infrastructure.News;
using IPop.Web.Components.News;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// /news/{id}/edit: the stored body reaches the editor under the id the script gave it, and Update stays off until it is there.
/// The same flow with real input: tests/news-edit.browser.cjs.
public class NewsEditLoadTests
{
    private const string Mount = "ipop.newsEditor.mount", SetHtml = "ipop.newsEditor.setHtml";
    private static readonly Guid PostId = Guid.NewGuid();

    [Fact]
    public async Task Stored_body_is_loaded_into_the_editor_the_script_registered()
    {
        using var ctx = Context(new(Type: "news", Title: "Move", Body: "<p>Old text</p>", BodyFormat: "html"));
        var setHtml = Ready(ctx, complete: true);

        var cut = Render(ctx);

        cut.WaitForAssertion(() => Assert.False(Update(cut).HasAttribute("disabled")));
        var call = Assert.Single(setHtml.Invocations);
        Assert.Equal(7, call.Arguments[0]);
        Assert.Equal("<p>Old text</p>", call.Arguments[1]);
        // Awaited: Update turns on while the renderer may still be busy, and Click() would only queue the event.
        await cut.Find(".nce-btn[aria-label^=Bold]").ClickAsync(new());
        Assert.Equal(7, ctx.JSInterop.Invocations["ipop.newsEditor.exec"].Single().Arguments[0]);
    }

    [Fact]
    public void Plain_body_keeps_its_lines_and_literal_text_in_the_editor()
    {
        using var ctx = Context(new(Type: "news", Title: "Move", Body: "One\r\nTwo  <nama>", BodyFormat: "plain"));
        var setHtml = Ready(ctx, complete: true);

        var cut = Render(ctx);

        cut.WaitForAssertion(() => Assert.Equal("<p>One<br>Two &nbsp;&lt;nama&gt;</p>", Assert.Single(setHtml.Invocations).Arguments[1]));
    }

    [Fact]
    public void Update_stays_off_when_the_editor_shows_less_than_the_stored_body()
    {
        using var ctx = Context(new(Type: "news", Title: "Move", Body: "<p>Old text</p>", BodyFormat: "html"));
        Ready(ctx, complete: false);

        var cut = Render(ctx);

        cut.WaitForAssertion(() => Assert.Contains("did not load", cut.Find("[role=alert]").TextContent));
        Assert.True(Update(cut).HasAttribute("disabled"));
        Assert.Equal(true, ctx.JSInterop.Invocations["ipop.newsEditor.setReadOnly"].Last().Arguments[1]);
    }

    [Fact]
    public void Update_stays_off_when_the_editor_cannot_start()
    {
        using var ctx = Context(new(Type: "news", Title: "Move", Body: "<p>Old text</p>", BodyFormat: "html"));   // loose interop: mount answers null

        var cut = Render(ctx);

        cut.WaitForAssertion(() => Assert.Contains("did not load", cut.Find("[role=alert]").TextContent));
        Assert.True(Update(cut).HasAttribute("disabled"));
    }

    [Fact]
    public void Update_stays_off_when_the_post_cannot_be_read()
    {
        using var ctx = Context(null);
        Ready(ctx, complete: true);

        var cut = Render(ctx);

        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[role=alert]")));
        Assert.True(Update(cut).HasAttribute("disabled"));
    }

    [Fact]
    public async Task Reload_after_a_conflict_shows_the_newer_body_over_what_was_typed()
    {
        var handler = new Handler(new(Type: "news", Title: "Move", Body: "<p>Old</p>", BodyFormat: "html")) { Newer = "<p>Newer</p>" };
        using var ctx = ContextFor(handler);
        var setHtml = Ready(ctx, complete: true);
        ctx.JSInterop.Setup<string>("ipop.newsEditor.getHtml", _ => true).SetResult("<p>Mine</p>");
        var cut = Render(ctx);
        cut.WaitForAssertion(() => Assert.False(Update(cut).HasAttribute("disabled")));

        await cut.InvokeAsync(() => cut.FindComponent<NewsRichEditor>().Instance.OnChange("<p>Mine</p>"));   // the autosave answers 409
        cut.WaitForAssertion(() => Assert.Contains("changed", cut.Find(".nc-conflict").TextContent), TimeSpan.FromSeconds(10));
        cut.FindAll(".nc-conflict button").Single(b => b.TextContent.Contains("Reload")).Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("<p>Newer</p>", setHtml.Invocations.Last().Arguments[1]);
            Assert.False(Update(cut).HasAttribute("disabled"));
        }, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Preview_right_after_typing_does_not_put_older_text_back_into_the_editor()
    {
        var handler = new Handler(new(Type: "news", Title: "Move", Body: "<p>Old</p>", BodyFormat: "html"));
        using var ctx = ContextFor(handler);
        var setHtml = Ready(ctx, complete: true);
        ctx.JSInterop.Setup<string>("ipop.newsEditor.getHtml", _ => true).SetResult("<p>one two</p>");
        var cut = Render(ctx);
        cut.WaitForAssertion(() => Assert.False(Update(cut).HasAttribute("disabled")));

        await cut.InvokeAsync(() => cut.FindComponent<NewsRichEditor>().Instance.OnChange("<p>one</p>"));
        cut.FindAll(".nc-top-actions button").Single(b => b.TextContent.Contains("Preview")).Click();

        cut.WaitForAssertion(() => Assert.Contains("one two", handler.Saved), TimeSpan.FromSeconds(5));
        cut.Render();
        Assert.Single(setHtml.Invocations);
        Assert.False(Update(cut).HasAttribute("disabled"));
    }

    [Fact]
    public async Task Preview_while_the_post_is_still_loading_does_not_empty_it()
    {
        var context = new TaskCompletionSource();
        var handler = new Handler(new(Type: "news", Title: "Move", Body: "<p>Old</p>", BodyFormat: "html")) { PostContext = context.Task };
        using var ctx = ContextFor(handler);
        var setHtml = Ready(ctx, complete: true);
        ctx.JSInterop.Setup<string>("ipop.newsEditor.getHtml", _ => true).SetResult("");
        var cut = Render(ctx);
        await handler.PostContextAsked.Task.WaitAsync(TimeSpan.FromSeconds(20));   // the draft is here, the editor still shows nothing

        cut.FindAll(".nc-top-actions button").Single(b => b.TextContent.Contains("Preview")).Click();
        context.SetResult();

        cut.WaitForAssertion(() => Assert.False(Update(cut).HasAttribute("disabled")));
        Assert.Equal("<p>Old</p>", Assert.Single(setHtml.Invocations).Arguments[1]);
    }

    [Fact]
    public async Task Update_goes_off_when_the_editor_drops_something_after_loading()
    {
        using var ctx = Context(new(Type: "news", Title: "Move", Body: "<p>Old</p>", BodyFormat: "html"));
        Ready(ctx, complete: true);
        var cut = Render(ctx);
        cut.WaitForAssertion(() => Assert.False(Update(cut).HasAttribute("disabled")));

        await cut.InvokeAsync(() => cut.FindComponent<NewsRichEditor>().Instance.OnIncomplete());

        cut.WaitForAssertion(() => Assert.Contains("did not load", cut.Find("[role=alert]").TextContent));
        Assert.True(Update(cut).HasAttribute("disabled"));
    }

    [Theory]
    [InlineData("<p><br></p>", true)]
    [InlineData("<p>&nbsp;</p><p> </p>", true)]
    [InlineData("", true)]
    [InlineData("<p>Hi</p>", false)]
    [InlineData("<figure data-news-media=\"3f2504e0-4f89-11d3-9a0c-0305e82c3301\"></figure>", false)]
    [InlineData("<figure data-news-youtube=\"dQw4w9WgXcQ\"></figure>", false)]
    [InlineData("<figure data-news-video-url=\"https://example.test/a.mp4\"></figure>", false)]
    public void A_body_without_words_or_media_is_blank(string body, bool blank) => Assert.Equal(blank, NewsHtml.IsBlank(body, "html"));

    private static AngleSharp.Dom.IElement Update(IRenderedComponent<NewsCompose> cut) => cut.Find(".nc-top-actions .nc-btn2.primary");
    private static IRenderedComponent<NewsCompose> Render(BunitContext ctx) => ctx.Render<NewsCompose>(p => p.Add(x => x.Id, PostId));

    private static JSRuntimeInvocationHandler<bool> Ready(BunitContext ctx, bool complete)
    {
        ctx.JSInterop.Setup<NewsRichEditor.MountResult?>(Mount, _ => true).SetResult(new(7, true));
        var setHtml = ctx.JSInterop.Setup<bool>(SetHtml, _ => true);
        setHtml.SetResult(complete);
        return setHtml;
    }

    private static BunitContext Context(NewsDraftSnapshotDto? snapshot) => ContextFor(new Handler(snapshot));
    private static BunitContext ContextFor(Handler handler)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton<OverlayStack>();
        ctx.Services.AddSingleton<ToastService>();
        ctx.Services.AddSingleton<ConfirmService>();
        ctx.Services.AddSingleton<PeopleLinks>();
        ctx.Services.AddSingleton(new PhoneState(ctx.JSInterop.JSRuntime));
        return ctx;
    }

    private sealed class Handler(NewsDraftSnapshotDto? snapshot) : HttpMessageHandler
    {
        private readonly Guid draftId = Guid.NewGuid();
        /// Someone saved this meanwhile: every autosave answers 409, a reload answers it.
        public string? Newer { get; init; }
        public string Saved { get; private set; } = "";
        public Task PostContext { get; init; } = Task.CompletedTask;
        public TaskCompletionSource PostContextAsked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private NewsDraftResultDto Draft(string? body, int version) => new(true, new(draftId, Guid.NewGuid(), "Jane Smith", PostId, "Move", 1, version, "active",
            snapshot! with { Body = body }, DateTime.UtcNow, DateTime.UtcNow), null);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            await Task.Yield();
            if (req.Method == HttpMethod.Put && Newer is not null)
                return new(HttpStatusCode.Conflict) { Content = JsonContent.Create(new NewsDraftResultDto(false, null, "version_conflict")) };
            if (req.Method == HttpMethod.Put) Saved = System.Text.Json.JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("snapshot").GetProperty("body").GetString()!;
            if (req.RequestUri!.AbsolutePath == $"/api/news/{PostId}") { PostContextAsked.TrySetResult(); await PostContext; }
            object? body = req.RequestUri!.AbsolutePath switch
            {
                "/api/news/counts" => new { canManage = true },
                "/api/news/composer/drafts" when req.Method == HttpMethod.Get => new NewsDraftListDto([]),
                "/api/news/composer/drafts" when snapshot is not null => Draft(snapshot.Body, 0),
                var path when path == $"/api/news/composer/drafts/{draftId}" => Draft(Newer ?? Saved, 1),
                _ => null,
            };
            return body is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
        }
    }
}
