using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using IPop.Application.News;
using IPop.Web.Components.News;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Going straight from one composer address to another. The real Router keeps the page instance when only the address
/// changes, so the composer of post A used to stay on screen under B's address and Update stored it in A.
/// The same flow with real input: tests/news-edit.browser.cjs.
public class NewsEditSwitchTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Everything_on_the_page_belongs_to_the_second_post_and_so_does_the_update()
    {
        var api = new Api();
        using var ctx = Context(api);
        var cut = Open(ctx, api.A.Url);
        Loaded(cut, "Post A");
        Assert.Contains("a.pdf", cut.Find(".nc-att-list").TextContent);

        Go(ctx, cut, api.B.Url);

        Loaded(cut, "Post B");
        Assert.Equal("<p>Body B</p>", cut.FindComponent<NewsRichEditor>().Instance.Value);
        Assert.Contains("Dept: BBB", cut.Find(".nc-chips").TextContent);
        Assert.DoesNotContain("AAA", cut.Markup);
        Assert.Contains("b.pdf", cut.Find(".nc-att-list").TextContent);
        Assert.DoesNotContain("a.pdf", cut.Markup);
        Assert.Contains("Cover · auto", cut.Find(".nc-cover").TextContent);   // A has "no cover"
        await cut.Find(".nc-title").InputAsync(new ChangeEventArgs { Value = "Post B changed" });
        await Update(cut).ClickAsync(new());

        await Until(() => api.Published.Count > 0);
        Assert.Equal([api.B.DraftId], api.Published);
        Assert.Empty(api.A.Saves);
        var saved = api.B.Saves.Last();
        Assert.Equal(("Post B changed", "<p>Body B</p>", "auto"), (saved.Title, saved.Body, saved.CoverMode));
        Assert.Equal("BBB", Assert.Single(saved.Targets!).Value);
        Assert.Equal([api.B.FileId], saved.AttachmentIds);
    }

    [Fact]
    public async Task An_autosave_of_the_first_post_that_ends_late_touches_nothing_of_the_second()
    {
        var api = new Api();
        api.A.SaveGate = new();
        using var ctx = Context(api);
        var cut = Open(ctx, api.A.Url);
        Loaded(cut, "Post A");
        await cut.Find(".nc-title").InputAsync(new ChangeEventArgs { Value = "Post A changed" });
        await Until(() => api.A.Saves.Count == 1);   // sent, no answer yet
        Go(ctx, cut, api.B.Url);
        Answer(ctx, cut, leave: true);
        Loaded(cut, "Post B");
        await cut.Find(".nc-title").InputAsync(new ChangeEventArgs { Value = "Post B changed" });

        api.A.SaveGate.SetResult();   // answers version 100 of A

        await Until(() => api.B.Saves.Count > 0);
        Assert.Equal("Post B changed", api.B.Saves[0].Title);
        Assert.Equal(200, api.B.BaseVersions[0]);
        Assert.Equal("Post A changed", Assert.Single(api.A.Saves).Title);
        Assert.Equal("Post B changed", Title(cut));
    }

    [Fact]
    public async Task A_late_conflict_of_the_first_post_does_not_warn_on_the_second()
    {
        var api = new Api();
        api.A.SaveGate = new();
        api.A.Conflict = true;
        using var ctx = Context(api);
        var cut = Open(ctx, api.A.Url);
        Loaded(cut, "Post A");
        await cut.Find(".nc-title").InputAsync(new ChangeEventArgs { Value = "Post A changed" });
        await Until(() => api.A.Saves.Count == 1);
        Go(ctx, cut, api.B.Url);
        Answer(ctx, cut, leave: true);
        Loaded(cut, "Post B");

        api.A.SaveGate.SetResult();
        await Task.Delay(500);

        Assert.Empty(ctx.Services.GetRequiredService<ToastService>().Active);
        Loaded(cut, "Post B");
    }

    [Fact]
    public async Task A_change_that_still_waits_for_its_autosave_is_dropped_after_leave_and_never_sent_to_the_second()
    {
        var api = new Api();
        using var ctx = Context(api);
        var cut = Open(ctx, api.A.Url);
        Loaded(cut, "Post A");
        await cut.Find(".nc-title").InputAsync(new ChangeEventArgs { Value = "Post A changed" });
        Go(ctx, cut, api.B.Url);
        Answer(ctx, cut, leave: true);
        Loaded(cut, "Post B");

        await Task.Delay(2500);   // longer than the autosave delay

        Assert.Empty(api.A.Saves);
        Assert.Empty(api.B.Saves);
    }

    [Fact]
    public async Task Unsaved_changes_stay_when_the_author_does_not_leave()
    {
        var api = new Api();
        api.A.SaveGate = new();
        using var ctx = Context(api);
        var cut = Open(ctx, api.A.Url);
        Loaded(cut, "Post A");
        await cut.Find(".nc-title").InputAsync(new ChangeEventArgs { Value = "Post A changed" });

        Go(ctx, cut, api.B.Url);
        Answer(ctx, cut, leave: false);

        Assert.EndsWith(api.A.Url, ctx.Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Equal("Post A changed", Title(cut));
        api.A.SaveGate.SetResult();
        await Until(() => api.A.Saves.LastOrDefault()?.Title == "Post A changed");
        Assert.Equal(0, api.B.Loads);
    }

    [Fact]
    public async Task Update_is_off_until_the_second_post_is_there()
    {
        var api = new Api();
        api.B.LoadGate = new();
        using var ctx = Context(api);
        var cut = Open(ctx, api.A.Url);
        Loaded(cut, "Post A");

        Go(ctx, cut, api.B.Url);

        await Until(() => api.B.Loads == 1);
        Assert.All(cut.FindAll(".nc-btn2.primary"), b => Assert.True(b.HasAttribute("disabled")));
        Assert.DoesNotContain("Post A", cut.Markup);
        api.B.LoadGate.SetResult();
        Loaded(cut, "Post B");
    }

    [Fact]
    public void Update_stays_off_when_the_second_post_cannot_load()
    {
        var api = new Api();
        api.B.Broken = true;
        using var ctx = Context(api);
        var cut = Open(ctx, api.A.Url);
        Loaded(cut, "Post A");

        Go(ctx, cut, api.B.Url);

        cut.WaitForAssertion(() => Assert.Contains("Could not open", cut.Find("[role=alert]").TextContent), Wait);
        Assert.All(cut.FindAll(".nc-btn2.primary"), b => Assert.True(b.HasAttribute("disabled")));
        Assert.DoesNotContain("Post A", cut.Markup);
    }

    [Fact]
    public async Task A_slow_first_post_does_not_land_on_the_second()
    {
        var api = new Api();
        api.A.LoadGate = new();
        using var ctx = Context(api);
        var cut = Open(ctx, api.A.Url);
        await Until(() => api.A.Loads == 1);
        Go(ctx, cut, api.B.Url);
        Loaded(cut, "Post B");

        api.A.LoadGate.SetResult();

        await Until(() => api.A.Answered);
        await Task.Delay(300);
        Loaded(cut, "Post B");
    }

    [Fact]
    public void New_post_starts_empty_after_an_edit_and_an_edit_opens_its_post_after_a_new_one()
    {
        var api = new Api();
        using var ctx = Context(api);
        var cut = Open(ctx, api.A.Url);
        Loaded(cut, "Post A");

        Go(ctx, cut, "/news/new");
        cut.WaitForAssertion(() => { Assert.Equal("New post", cut.Find("h1").TextContent); Assert.False(Update(cut).HasAttribute("disabled")); }, Wait);
        Assert.Equal("", Title(cut));
        Assert.DoesNotContain("AAA", cut.Markup);
        Assert.Equal(1, api.New.Loads);

        Go(ctx, cut, api.B.Url);
        Loaded(cut, "Post B");
    }

    [Fact]
    public void Another_draft_of_a_new_post_replaces_the_one_on_screen()
    {
        var api = new Api();
        using var ctx = Context(api);
        var cut = Open(ctx, $"/news/new?draft={api.A.DraftId}");
        Loaded(cut, "Post A");

        Go(ctx, cut, $"/news/new?draft={api.B.DraftId}");
        Loaded(cut, "Post B");

        Go(ctx, cut, "/news/new");
        cut.WaitForAssertion(() => { Assert.Equal("", Title(cut)); Assert.Equal(1, api.New.Loads); }, Wait);
    }

    [Fact]
    public void Leaving_a_draft_for_another_page_does_not_start_a_new_draft()
    {
        var api = new Api();
        using var ctx = Context(api);
        // The app's router awaits its guard, so the composer is still there when the address has already changed.
        var cut = Open(ctx, $"/news/new?draft={api.A.DraftId}", guardMs: 400);
        Loaded(cut, "Post A");

        Go(ctx, cut, "/no-such-page");

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".nc-title")), Wait);
        Assert.Equal(0, api.New.Loads);
    }

    private static AngleSharp.Dom.IElement Update(IRenderedComponent<Router> cut) => cut.Find(".nc-top-actions .nc-btn2.primary");
    private static string? Title(IRenderedComponent<Router> cut) => cut.Find(".nc-title").GetAttribute("value");
    private static void Loaded(IRenderedComponent<Router> cut, string title) => cut.WaitForAssertion(() =>
    {
        Assert.Equal(title, Title(cut));
        Assert.False(Update(cut).HasAttribute("disabled"));
    }, Wait);

    /// What reached the server draws nothing, and WaitForAssertion only looks again after a render.
    private static async Task Until(Func<bool> done)
    {
        for (var end = DateTime.UtcNow + Wait; !done() && DateTime.UtcNow < end;) await Task.Delay(50);
        Assert.True(done());
    }

    private static IRenderedComponent<Router> Open(BunitContext ctx, string url, int guardMs = 0)
    {
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo(url);
        return ctx.Render<Router>(p => p.Add(x => x.AppAssembly, typeof(NewsCompose).Assembly)
            .Add(x => x.OnNavigateAsync, _ => guardMs == 0 ? Task.CompletedTask : Task.Delay(guardMs))
            .Add(x => x.Found, route => b => { b.OpenComponent<RouteView>(0); b.AddAttribute(1, "RouteData", route); b.CloseComponent(); })
            .Add(x => x.NotFound, b => b.AddContent(0, "Nothing here")));
    }

    private static void Go(BunitContext ctx, IRenderedComponent<Router> cut, string url) =>
        cut.InvokeAsync(() => ctx.Services.GetRequiredService<NavigationManager>().NavigateTo(url));

    private static void Answer(BunitContext ctx, IRenderedComponent<Router> cut, bool leave)
    {
        var confirm = ctx.Services.GetRequiredService<ConfirmService>();
        cut.WaitForAssertion(() => Assert.Contains("Leave", confirm.Current?.Title), Wait);
        cut.InvokeAsync(() => confirm.Resolve(leave));
    }

    private static BunitContext Context(Api api)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.Setup<NewsRichEditor.MountResult?>("ipop.newsEditor.mount", _ => true).SetResult(new(7, true));
        ctx.JSInterop.Setup<bool>("ipop.newsEditor.setHtml", _ => true).SetResult(true);
        // Like the script: an editor nobody typed in answers the html it was given last.
        ctx.JSInterop.Setup<string>("ipop.newsEditor.getHtml", _ => ctx.JSInterop.Invocations["ipop.newsEditor.setHtml"].LastOrDefault().Arguments?[1] is "<p>Body A</p>").SetResult("<p>Body A</p>");
        ctx.JSInterop.Setup<string>("ipop.newsEditor.getHtml", _ => ctx.JSInterop.Invocations["ipop.newsEditor.setHtml"].LastOrDefault().Arguments?[1] is "<p>Body B</p>").SetResult("<p>Body B</p>");
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton<OverlayStack>();
        ctx.Services.AddSingleton<ToastService>();
        ctx.Services.AddSingleton<ConfirmService>();
        ctx.Services.AddSingleton<PeopleLinks>();
        ctx.Services.AddSingleton(new PhoneState(ctx.JSInterop.JSRuntime));
        return ctx;
    }

    private sealed class Post(string? name, int version)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public Guid DraftId { get; } = Guid.NewGuid();
        public Guid FileId { get; } = Guid.NewGuid();
        public string? Name => name;
        public int Version { get; set; } = version;
        public string Url => $"/news/{Id}/edit";
        public TaskCompletionSource? LoadGate { get; set; }
        public TaskCompletionSource? SaveGate { get; set; }
        public bool Broken { get; set; }
        public bool Conflict { get; set; }
        public int Loads;
        public volatile bool Answered;
        public List<NewsDraftSnapshotDto> Saves { get; } = [];
        public List<int> BaseVersions { get; } = [];

        public NewsDraftResultDto Draft() => new(true, new(DraftId, Guid.NewGuid(), "Jane Smith", name is null ? null : Id, name ?? "", 1, Version, "active",
            name is null ? new() : new("news", "Post " + name, $"<p>Body {name}</p>", "html", CoverMode: name == "A" ? "none" : "auto",
                Targets: [new("department", new string(name[0], 3))], AttachmentIds: [FileId]), DateTime.UtcNow, DateTime.UtcNow), null);
    }

    /// Two published posts with their own drafts, plus the draft of a new post.
    private sealed class Api : HttpMessageHandler
    {
        public Post A { get; } = new("A", 100);
        public Post B { get; } = new("B", 200);
        public Post New { get; } = new(null, 0);
        public List<Guid> Published { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            await Task.Yield();
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/news/counts") return Json(new { canManage = true });
            if (path == "/api/news/composer/drafts" && req.Method == HttpMethod.Get) return Json(new NewsDraftListDto([]));
            if (path == "/api/news/composer/drafts")
            {
                var wanted = (await req.Content!.ReadFromJsonAsync<CreateNewsDraftRequest>(ct))!.PostId;
                return await LoadAsync(wanted is null ? New : wanted == A.Id ? A : B);
            }
            foreach (var post in new[] { A, B, New })
            {
                if (path == $"/api/news/{post.Id}")
                    return Json(new { id = post.Id, status = "published", attachments = new[] { new { id = post.FileId, fileName = post.Name!.ToLowerInvariant() + ".pdf", contentType = "application/pdf", size = 10 } } });
                if (path == $"/api/news/composer/drafts/{post.DraftId}/publish")
                {
                    lock (Published) Published.Add(post.DraftId);
                    return new(HttpStatusCode.UnprocessableEntity) { Content = JsonContent.Create(new { success = false, error = "forbidden" }) };   // stay on the page
                }
                if (path != $"/api/news/composer/drafts/{post.DraftId}") continue;
                if (req.Method != HttpMethod.Put) return await LoadAsync(post);
                var body = JsonSerializer.Deserialize<SaveNewsDraftRequest>(await req.Content!.ReadAsStringAsync(ct), JsonSerializerOptions.Web)!;
                post.BaseVersions.Add(body.BaseVersion);
                post.Saves.Add(body.Snapshot);
                if (post.SaveGate is not null) await post.SaveGate.Task;
                if (post.Conflict) return new(HttpStatusCode.Conflict) { Content = JsonContent.Create(new NewsDraftResultDto(false, null, "version_conflict")) };
                post.Version++;
                return Json(post.Draft());
            }
            return new(HttpStatusCode.NotFound);
        }

        private static async Task<HttpResponseMessage> LoadAsync(Post post)
        {
            Interlocked.Increment(ref post.Loads);
            if (post.LoadGate is not null) await post.LoadGate.Task;
            post.Answered = true;
            return post.Broken ? new(HttpStatusCode.InternalServerError) : Json(post.Draft());
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
