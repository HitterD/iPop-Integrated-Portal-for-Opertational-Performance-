using IPop.Application.Hub;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Components.HubUi;

/// What the Hub page and its pieces share: the list, the open topic, which menu/dialog is open, and one way to run an
/// API call (show the new topic, or a toast with the reason). Created per page; pieces get it as a cascading value.
public sealed partial class HubSession(HubApi api, AuthState auth, ToastService toasts, NavigationManager nav, IJSRuntime js, HttpClient http)
{
    public HubApi Api => api;
    public AuthState Auth => auth;
    public ToastService Toasts => toasts;
    public NavigationManager Nav => nav;
    public IJSRuntime JS => js;
    public string ApiBase => http.BaseAddress?.ToString() ?? "";
    public Guid Me => auth.Me?.UserId ?? Guid.Empty;

    public event Action? Changed;
    public void Notify() => Changed?.Invoke();

    // ── data ──
    public HubListDto? List { get; set; }
    public string? ListError { get; set; }
    private HubTopicDto? topic;
    public HubTopicDto? Topic
    {
        get => topic;
        set
        {
            topic = value;
            tree = null;
            if (value is not null) NewIds.UnionWith(value.Posts.Where(x => x.IsNew).Select(x => x.Id));
        }
    }
    public HubGateDto? Gate { get; set; }
    public string? TopicError { get; set; }
    public bool LoadingTopic { get; set; }

    // ── what is open ──
    /// "react:{postId}", "more:{postId}", "share:{postId}", "topicmore", "history", "kinds", "ask"…
    public string? Menu { get; set; }
    /// invite | share | solve | reopen | files | new
    public string? Dialog { get; set; }
    /// The post being quoted in the composer.
    public HubPostDto? Quote { get; set; }
    public Guid? EditingPost { get; set; }
    /// The view Edit was pressed in (0 = the topic, 1… = focused levels): the post is also mounted in the others.
    public int EditingDepth { get; set; }
    public Guid? EditingPoint { get; set; }
    /// "Add to resolution" from a post: the new point editor starts from it.
    public HubPostDto? PointFrom { get; set; }
    public Guid? NewPointDraft { get; set; }
    public string? PopReact { get; set; }
    public Guid? FlashPost { get; set; }
    public HubViewerState? Viewer { get; set; }
    /// Live "X is editing" per point (who, until).
    public Dictionary<Guid, (string Name, DateTime Until)> OthersEditing { get; } = [];

    public bool IsMember => Topic is { } t && t.People.Any(p => p.Id == Me);
    public bool CanWrite => IsMember && Topic!.SolvedAt is null;
    public bool Solved => Topic?.SolvedAt is not null;
    public bool IsStarter => Topic?.CreatedBy.Id == Me;

    public void Toggle(string menu) { Menu = Menu == menu ? null : menu; Notify(); }
    public void CloseMenus() { if (Menu is null) return; Menu = null; Notify(); }
    public void Open(string dialog) { Menu = null; Dialog = dialog; Notify(); }
    public void CloseDialog() { Dialog = null; Notify(); }

    /// Runs a call that returns the topic: shows it, or says why not. ok = the success toast (null = none).
    public async Task<bool> RunAsync(Func<Task<HubCall<HubTopicDto>>> call, string? ok = null)
    {
        var r = await call();
        if (!r.Ok)
        {
            toasts.Show(r.Message ?? "That didn't work. Try again.", r.Code == "conflict" ? ToastKind.Warning : ToastKind.Error);
            if (r.Code == "conflict" && Topic is not null) await ReloadTopicAsync(peek: true);
            Notify();
            return false;
        }
        if (r.Value is not null) Topic = r.Value;
        if (ok is not null) toasts.Show(ok, ToastKind.Success);
        Notify();
        return true;
    }

    /// The New topic modal answers Esc itself (it may ask before discarding).
    public Func<Task>? NewTopicEscape { get; set; }

    public Func<Guid, bool, Task>? Reload { get; set; }
    public Task ReloadTopicAsync(bool peek) => Topic is null || Reload is null ? Task.CompletedTask : Reload(Topic.Id, peek);
    public Func<Task>? ReloadList { get; set; }
    public Task ReloadListAsync() => ReloadList?.Invoke() ?? Task.CompletedTask;

    public HubPersonDto? Person(Guid id) => Topic?.People.FirstOrDefault(p => p.Id == id);

    public string TopicLink(Guid id) => new Uri(new Uri(nav.BaseUri), $"hub/{id}").ToString();

    public async Task CopyLinkAsync(string url)
    {
        Menu = null;
        bool ok;
        try { ok = await js.InvokeAsync<bool>("ipopHub.copy", url); } catch (JSException) { ok = false; }
        toasts.Show(ok ? "Link copied. Only people in the topic can open it." : "Couldn't copy the link.", ok ? ToastKind.Success : ToastKind.Error);
        Notify();
    }

    public async Task DownloadAsync(HubFileDto f)
    {
        try { await js.InvokeVoidAsync("ipopHub.open", ApiBase, auth.AccessToken, f.Id.ToString(), f.FileName, false); }
        catch (JSException) { toasts.Show("The file couldn't be downloaded. Try again.", ToastKind.Error); }
    }

    public void OpenViewer(IReadOnlyList<HubFileDto> files, HubFileDto start, HubPostDto? post)
    {
        Menu = null;
        Viewer = new HubViewerState(files.ToList(), files.ToList().IndexOf(start) is var i && i >= 0 ? i : 0, post);
        Notify();
    }
}

public sealed record HubViewerState(List<HubFileDto> Files, int Index, HubPostDto? Post)
{
    public HubFileDto Current => Files[Math.Clamp(Index, 0, Files.Count - 1)];
}
