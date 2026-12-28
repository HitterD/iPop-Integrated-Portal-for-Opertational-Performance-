using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using IPop.Application.Notes;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Xunit;
using NotesPage = IPop.Web.Pages.Notes;

namespace IPop.Tests;

/// Moving your own page to Trash: the server tells every live connection on it "noteAccessLost" (yours included), before or
/// after it answers the DELETE. That must not read as "You no longer have access to this page."; a real loss still must.
public class NotesTrashAccessToastTests
{
    private const string Lost = "You no longer have access to this page.";

    [Fact]
    public async Task Deleting_the_open_page_shows_no_access_toast_when_the_event_beats_the_response()
    {
        await using var h = new Harness();
        var page = h.AddPage("Mine");
        var cut = h.Open(page);
        h.OnDelete = () => cut.Instance.OnRefused("not_found", false);

        h.DeleteFromHeader(cut);

        cut.WaitForAssertion(() => Assert.Contains(h.Toasts, t => t.Contains("moved to Trash")));
        Assert.DoesNotContain(Lost, h.Toasts);
        Assert.EndsWith("/notes", h.Url);
    }

    [Fact]
    public async Task An_event_arriving_after_the_response_shows_nothing_and_the_editor_has_already_left()
    {
        await using var h = new Harness();
        var page = h.AddPage("Mine");
        var cut = h.Open(page);
        var editorLeft = false;
        h.OnSidebarAfterDelete = () =>
        {
            editorLeft = h.Editor.Invocations.Any(i => i.Identifier == "destroy");
            cut.Instance.OnRefused("not_found", false);
        };

        h.DeleteFromHeader(cut);

        cut.WaitForAssertion(() => Assert.Contains(h.Toasts, t => t.Contains("moved to Trash")));
        Assert.True(editorLeft, "the editor must leave the trashed page before the slower work that follows");
        Assert.DoesNotContain(Lost, h.Toasts);
    }

    [Fact]
    public async Task Deleting_a_parent_from_the_sidebar_shows_no_access_toast_for_the_open_sub_page()
    {
        await using var h = new Harness();
        var parent = h.AddPage("Parent");
        var child = h.AddPage("Child", parent);
        var cut = h.Open(child);
        h.OnDelete = () => cut.Instance.OnRefused("not_found", false);

        cut.FindAll(".nt-side .nt-row").First(r => r.TextContent.Contains("Parent"))
            .QuerySelector("[aria-label='Page options']")!.Click();
        cut.Find("button.mi.danger").Click();

        cut.WaitForAssertion(() => Assert.Contains(h.Toasts, t => t.Contains("moved to Trash")));
        Assert.DoesNotContain(Lost, h.Toasts);
    }

    [Fact]
    public async Task If_the_delete_fails_a_real_loss_of_access_is_still_said()
    {
        await using var h = new Harness { DeleteStatus = HttpStatusCode.NotFound }; // someone else trashed it first
        var page = h.AddPage("Mine");
        var cut = h.Open(page);
        h.OnDelete = () => cut.Instance.OnRefused("not_found", false);

        h.DeleteFromHeader(cut);

        cut.WaitForAssertion(() => Assert.Contains(Lost, h.Toasts));
        Assert.Contains("Couldn't delete the page", h.Toasts);
    }

    [Fact]
    public async Task Someone_else_deleting_the_open_page_is_still_told()
    {
        await using var h = new Harness();
        var page = h.AddPage("Theirs");
        var cut = h.Open(page);

        await cut.InvokeAsync(() => cut.Instance.OnRefused("not_found", false));

        Assert.Contains(Lost, h.Toasts);
    }

    [Fact]
    public async Task Losing_the_open_page_while_deleting_an_unrelated_one_is_still_told()
    {
        await using var h = new Harness();
        var open = h.AddPage("Open");
        h.AddPage("Unrelated");
        var cut = h.Open(open);
        h.OnDelete = () => cut.Instance.OnRefused("not_found", false);

        cut.FindAll(".nt-side .nt-row").First(r => r.TextContent.Contains("Unrelated"))
            .QuerySelector("[aria-label='Page options']")!.Click();
        cut.Find("button.mi.danger").Click();

        cut.WaitForAssertion(() => Assert.Contains(h.Toasts, t => t.Contains("moved to Trash")));
        Assert.Contains(Lost, h.Toasts);
    }

    [Fact]
    public async Task A_refusal_held_for_one_page_is_not_said_on_the_page_opened_meanwhile()
    {
        await using var h = new Harness { DeleteStatus = HttpStatusCode.NotFound, DeleteGate = new() };
        var a = h.AddPage("Page A");
        var b = h.AddPage("Page B");
        var cut = h.Open(a);
        h.OnDelete = () => cut.Instance.OnRefused("not_found", false);
        h.DeleteFromHeader(cut);

        cut.Render(p => p.Add(x => x.Id, b.Id)); // the DELETE has not answered yet
        cut.WaitForAssertion(() => Assert.Equal(2, h.Mounts));
        await cut.InvokeAsync(h.DeleteGate.SetResult);

        cut.WaitForAssertion(() => Assert.Contains("Couldn't delete the page", h.Toasts));
        Assert.DoesNotContain(Lost, h.Toasts);
        Assert.Empty(cut.FindAll(".nt-error"));
    }

    [Theory]
    [InlineData(typeof(HttpRequestException))] // connection lost
    [InlineData(typeof(TaskCanceledException))] // request timed out
    public async Task A_delete_that_never_gets_an_answer_is_a_failed_delete(Type error)
    {
        await using var h = new Harness { DeleteError = (Exception)Activator.CreateInstance(error)! };
        var page = h.AddPage("Mine");
        var cut = h.Open(page);
        h.OnDelete = () => cut.Instance.OnRefused("not_found", false);

        h.DeleteFromHeader(cut);

        cut.WaitForAssertion(() => Assert.Contains(Lost, h.Toasts));
        Assert.Contains("Couldn't delete the page", h.Toasts);
    }

    private sealed class Harness : HttpMessageHandler, IAsyncDisposable
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private readonly BunitContext ctx = new();
        private readonly List<NoteListItemDto> pages = [];
        private bool deleted;

        private readonly BunitJSModuleInterop module;
        public BunitJSModuleInterop Editor { get; }
        public Action? OnDelete { get; set; }
        public Action? OnSidebarAfterDelete { get; set; }
        public HttpStatusCode DeleteStatus { get; init; } = HttpStatusCode.OK;
        public TaskCompletionSource? DeleteGate { get; init; }
        public Exception? DeleteError { get; init; }
        public int Mounts => module.Invocations["mount"].Count;
        public List<string> Toasts => ctx.Services.GetRequiredService<ToastService>().Active.Select(t => t.Message).ToList();
        public string Url => ctx.Services.GetRequiredService<NavigationManager>().Uri;

        public Harness()
        {
            ctx.JSInterop.Mode = JSRuntimeMode.Loose;
            module = ctx.JSInterop.SetupModule(NotesPage.EditorModulePath);
            module.Mode = JSRuntimeMode.Loose;
            Editor = module.SetupModule(i => i.Identifier == "mount");
            Editor.Mode = JSRuntimeMode.Loose;

            var http = new HttpClient(this) { BaseAddress = new("http://localhost/") };
            var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
            typeof(AuthState).GetProperty("Me")!.SetValue(auth, new DirectoryEmployeeDto("E1", "Olive", null, null, null, null, null, null, "", null, null, "on", ["Employee"]));
            typeof(AuthState).GetProperty("Permissions")!.SetValue(auth, new HashSet<string> { "notes.read", "notes.write" });
            var s = ctx.Services;
            s.AddSingleton(http);
            s.AddSingleton(auth);
            s.AddSingleton<ToastService>();
            s.AddSingleton<ConfirmService>();
            s.AddSingleton<OverlayStack>();
            s.AddSingleton<PageCache>();
            s.AddSingleton<PhoneState>();
            s.AddSingleton<PeopleLinks>();
            s.AddSingleton<CalendarLinks>();
            s.AddSingleton<ChatAttachments>();
            s.AddSingleton<MediaStream>();
            s.AddSingleton<PracticeGate>();
            s.AddSingleton<PracticeSandbox>();
            s.AddSingleton<CallState>();
            s.AddSingleton<TutorialState>();
            s.AddSingleton(p => new ChatState(auth, http, null, p.GetRequiredService<IJSRuntime>()));
            s.AddSingleton(p => new NotificationState(auth, http, p.GetRequiredService<ToastService>(), p.GetRequiredService<IJSRuntime>()));
        }

        public NoteListItemDto AddPage(string title, NoteListItemDto? parent = null)
        {
            var p = new NoteListItemDto(Guid.NewGuid(), parent?.Id, title, "📄", "owner", true, false, false, false, 0, 0, DateTime.UtcNow, "Olive");
            pages.Add(p);
            return p;
        }

        public IRenderedComponent<NotesPage> Open(NoteListItemDto page)
        {
            var cut = ctx.Render<NotesPage>(p => p.Add(x => x.Id, page.Id));
            cut.WaitForAssertion(() => Assert.Single(module.Invocations["mount"]));
            return cut;
        }

        public void DeleteFromHeader(IRenderedComponent<NotesPage> cut)
        {
            cut.Find("button[aria-label='More']").Click();
            cut.Find("button.mi.danger").Click();
        }

        private NotePageDto Dto(NoteListItemDto p)
        {
            var crumbs = new List<NoteCrumbDto>();
            for (var at = p.ParentId; at is { } id; )
            {
                var up = pages.First(x => x.Id == id);
                crumbs.Insert(0, new(up.Id, up.Title, up.Emoji));
                at = up.ParentId;
            }
            return new(p.Id, p.ParentId, p.Title, p.Emoji, null, "default", "default", false, false, false, "owner", false, false,
                "Olive", "", DateTime.UtcNow, DateTime.UtcNow, "Olive", 0, 0, 0, crumbs, [], []);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            if (r.Method == HttpMethod.Delete)
            {
                OnDelete?.Invoke();
                if (DeleteGate is not null) await DeleteGate.Task;
                if (DeleteError is not null) throw DeleteError;
                deleted = DeleteStatus == HttpStatusCode.OK;
                return Reply(DeleteStatus, "{}");
            }
            if (path == "/api/notes/sidebar")
            {
                if (deleted) OnSidebarAfterDelete?.Invoke();
                return Reply(HttpStatusCode.OK, JsonSerializer.Serialize(new NoteSidebarDto(pages, []), Json));
            }
            if (pages.FirstOrDefault(p => path == $"/api/notes/{p.Id}") is { } page)
                return Reply(HttpStatusCode.OK, JsonSerializer.Serialize(Dto(page), Json));
            return Reply(HttpStatusCode.NotFound, "{}");
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        public new async ValueTask DisposeAsync()
        {
            await ctx.DisposeAsync();
            base.Dispose();
        }
    }
}
