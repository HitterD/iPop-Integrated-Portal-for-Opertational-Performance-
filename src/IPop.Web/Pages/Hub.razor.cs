// The Hub — private cross-department topics, Threads/X style (BIGIS 68; mockup approved by the owner).
// Three fixed columns: the app sidebar, the topic list, the open topic. This page owns loading, live updates
// ("hubChanged", "hubEditing") and read marking; the pieces live in Components/HubUi and share a HubSession.
using IPop.Application.Hub;
using IPop.Web.Components.HubUi;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Hub
{
    [Parameter] public Guid? Id { get; set; }
    /// ?p={post}: the post a copied link or a notification points at. Only the scroll target — access is by topic.
    [SupplyParameterFromQuery(Name = "p")] public string? PostParam { get; set; }
    [CascadingParameter] public IPop.Web.Layout.MainLayout? Layout { get; set; }

    [Inject] private AuthState Auth { get; set; } = default!;
    [Inject] private HubApi Api { get; set; } = default!;
    [Inject] private BadgeState Badges { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private PageCache Cache { get; set; } = default!;
    [Inject] private HttpClient Http { get; set; } = default!;

    internal const string CacheKey = "hub.list.v2";
    private HubSession session = default!;
    private ElementReference root;
    private readonly List<IDisposable> subs = [];
    private DotNetObjectReference<Hub>? self;
    private Guid? loadedId, linked;
    private bool attentive, mounted, disposed, linkRetried;
    private string? linkParam;
    /// The focused view hides the phone's bars and owns one Back entry.
    private bool focusChrome;

    protected override async Task OnInitializedAsync()
    {
        Layout?.SetHeader("The Hub", "Ask other departments, decide in writing");
        session = new HubSession(Api, Auth, Toasts, Nav, JS, Http)
        {
            List = Cache.Peek<HubListDto>(CacheKey),
        };
        session.Reload = (id, peek) => LoadTopicAsync(id, peek);
        session.ReloadList = LoadListAsync;
        session.Changed += () => { if (!disposed) _ = InvokeAsync(StateHasChanged); };
        subs.Add(Auth.On<Guid>(HubEvents.Changed, id => _ = InvokeAsync(() => OnLiveAsync(id))));
        subs.Add(Auth.On<HubEditingDto>(HubEvents.Editing, e => _ = InvokeAsync(() => OnEditing(e))));
        await LoadListAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        // Before the "same topic" return: the same topic can be opened again at another post. Only a changed link
        // counts: parameters are also set again when the layout re-renders.
        if (PostParam != linkParam || loadedId != Id)
        {
            linkParam = PostParam;
            linked = Guid.TryParse(PostParam, out var post) ? post : null;
            linkRetried = false;
        }
        if (Id is null) { await LeaveFocusChromeAsync(); session.ResetThread(); session.Topic = null; session.Gate = null; session.TopicError = null; loadedId = null; return; }
        if (loadedId == Id) return;
        loadedId = Id;
        await LeaveFocusChromeAsync();
        session.ResetThread();
        session.Quote = null; session.Menu = null; session.EditingPost = null; session.EditingPoint = null;
        session.PointFrom = null; session.Viewer = null; session.OthersEditing.Clear(); session.Gate = null;
        if (session.Dialog is not "new") session.Dialog = null;
        if (session.Topic?.Id != Id) session.Topic = null;
        var peek = !attentive;
        await LoadTopicAsync(Id.Value, peek);
        // Opened straight from a link: the page learned it is being looked at while the topic was still loading.
        if (peek && attentive && Id is { } id && session.Topic?.Id == id) await MarkReadAsync(id);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (disposed) return;
        try
        {
            if (!mounted)
            {
                mounted = true;
                self = DotNetObjectReference.Create(this);
                attentive = await JS.InvokeAsync<bool>("ipopHub.mount", root, self, session.ApiBase, Auth.AccessToken);
                if (attentive && session.Topic is { } t && session.Topic.Posts.Any(p => p.IsNew)) await MarkReadAsync(t.Id);
            }
            else await JS.InvokeVoidAsync("ipopHub.token", Auth.AccessToken);
            if (linked is { } l && session.Topic?.Id == Id) await ShowLinkedAsync(l);
            await SyncFocusChromeAsync();
            if (session.FlashPost is { } f) { session.FlashPost = null; await JS.InvokeVoidAsync("ipopHub.after", f.ToString()); }
        }
        catch (JSDisconnectedException) { }
        catch (InvalidOperationException) { }
        catch (JSException) { }
    }

    // ── Loading ──

    private async Task LoadListAsync()
    {
        var r = await Api.ListAsync("all", null);
        if (!r.Ok) { session.ListError = session.List is null ? r.Message : null; session.Notify(); return; }
        session.List = r.Value;
        session.ListError = null;
        Cache.Put(CacheKey, session.List!);
        session.Notify();
    }

    private async Task LoadTopicAsync(Guid id, bool peek)
    {
        session.LoadingTopic = session.Topic?.Id != id;
        var r = await Api.GetAsync(id, peek);
        session.LoadingTopic = false;
        if (Id != id) return;
        if (r.Ok)
        {
            session.Topic = r.Value; session.TopicError = null; session.Gate = null;
            if (!peek) await AfterReadAsync(id);
        }
        else if (r.Code == "not_found")
        {
            // Not in this topic (a shared link): the gate says only who started it and how many are in it.
            session.Topic = null;
            session.ResetThread();
            var g = await Api.GateAsync(id);
            session.Gate = g.Ok ? g.Value : null;
            session.TopicError = g.Ok ? null : g.Message;
            if (g.Value?.Member == true) { session.Gate = null; await LoadTopicAsync(id, peek); return; }
        }
        else session.TopicError = r.Message;
        session.Notify();
    }

    private async Task AfterReadAsync(Guid id)
    {
        if (session.List is { } list)
            session.List = list with { Topics = list.Topics.Select(t => t.Id == id ? t with { Unread = false } : t).ToList() };
        await Badges.RefreshAsync();
    }

    private async Task MarkReadAsync(Guid id)
    {
        var r = await Api.MarkReadAsync(id);
        if (r.Ok && r.Value) await AfterReadAsync(id);
    }

    private async Task OnLiveAsync(Guid id)
    {
        if (disposed) return;
        await LoadListAsync();
        if (Id != id) return;
        var known = session.Topic?.Posts.Select(p => p.Id).ToHashSet() ?? [];
        // In the background (hidden tab or another window focused) it is only peeked: it stays unread for me.
        await LoadTopicAsync(id, peek: true);
        if (attentive && session.Topic is { } t && t.Posts.Any(p => !known.Contains(p.Id))) await MarkReadAsync(id);
        // No jump: someone may be reading higher up. The "N new replies" button takes them there.
        session.Notify();
    }

    private void OnEditing(HubEditingDto e)
    {
        if (e.TopicId != Id || e.UserId == session.Me) return;
        if (e.Editing) session.OthersEditing[e.PointId] = (e.Name, DateTime.UtcNow.AddSeconds(20));
        else session.OthersEditing.Remove(e.PointId);
        session.Notify();
    }

    [JSInvokable]
    public async Task OnAttention(bool now)
    {
        attentive = now;
        if (now && Id is { } id && session.Topic?.Id == id) await MarkReadAsync(id);
    }

    [JSInvokable]
    public Task OnEscape()
    {
        if (session.Viewer is not null) session.Viewer = null;
        else if (session.Dialog is "new") return session.NewTopicEscape?.Invoke() ?? Task.CompletedTask;   // it may ask first
        else if (session.Dialog is not null) session.Dialog = null;
        else if (session.Menu is not null) session.Menu = null;
        else if (session.EditingPoint is not null || session.NewPointDraft is not null) { session.EditingPoint = null; session.NewPointDraft = null; session.PointFrom = null; }
        else if (session.EditingPost is not null) session.EditingPost = null;
        else if (session.Quote is not null) session.Quote = null;
        else if (session.Focus is not null) session.BackFocus();
        else return Task.CompletedTask;
        session.Notify();
        return Task.CompletedTask;
    }

    // ── The linked post (?p=) ──

    private async Task ShowLinkedAsync(Guid post)
    {
        linked = null;
        if (!session.ShowLinked(post))
        {
            // A notification can arrive before the live reload that brings its post: read the topic once more.
            if (!linkRetried)
            {
                linkRetried = true;
                var (topicId, asked) = (Id!.Value, linkParam);
                await LoadTopicAsync(topicId, peek: true);
                // Only now try again: a render while it was loading would still see the old topic.
                if (Id == topicId && linkParam == asked) { linked = post; session.Notify(); }
                return;
            }
            Toasts.Show("That reply isn't there any more.", ToastKind.Info);
        }
        // Drop ?p= so the same notification works again.
        if (PostParam is not null) Nav.NavigateTo($"/hub/{Id}", replace: true);
    }

    // ── The focused view on a phone: full screen, and Back steps out of it ──

    private async Task SyncFocusChromeAsync()
    {
        var focused = session.Focus is not null;
        if (focused == focusChrome) return;
        focusChrome = focused;
        if (focused) await PushFocusBackAsync();
        else
        {
            await JS.InvokeVoidAsync("ipop.mobile.popDetail");
            await JS.InvokeVoidAsync("ipop.mobile.hideTabbar", false);
        }
    }

    private async Task PushFocusBackAsync()
    {
        if (await JS.InvokeAsync<bool>("ipop.mobile.pushDetail", self, nameof(OnFocusBack)))
            await JS.InvokeVoidAsync("ipop.mobile.hideTabbar", true);
    }

    [JSInvokable]
    public async Task OnFocusBack()
    {
        session.BackFocus();
        // The browser used up our entry: take a new one while a level is still open.
        if (session.Focus is not null) await PushFocusBackAsync();
        else { focusChrome = false; await JS.InvokeVoidAsync("ipop.mobile.hideTabbar", false); }
    }

    /// Navigating elsewhere: forget the Back entry (stepping back now would undo the navigation).
    private async Task LeaveFocusChromeAsync()
    {
        if (!focusChrome) return;
        focusChrome = false;
        try
        {
            await JS.InvokeVoidAsync("ipop.mobile.clearDetail");
            await JS.InvokeVoidAsync("ipop.mobile.hideTabbar", false);
        }
        catch (JSDisconnectedException) { } catch (JSException) { } catch (InvalidOperationException) { }
    }

    private async Task OnPostedAsync(HubTopicDto t)
    {
        session.Topic = t;
        loadedId = t.Id;
        await LoadListAsync();
        Nav.NavigateTo($"/hub/{t.Id}");
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        foreach (var s in subs) s.Dispose();
        await LeaveFocusChromeAsync();
        try { await JS.InvokeVoidAsync("ipopHub.unmount"); } catch (JSDisconnectedException) { } catch (JSException) { } catch (InvalidOperationException) { }
        self?.Dispose();
    }
}
