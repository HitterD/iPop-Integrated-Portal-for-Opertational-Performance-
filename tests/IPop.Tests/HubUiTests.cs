using System.Reflection;
using Bunit;
using IPop.Web.Components.HubUi;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Xunit;
using H = IPop.Tests.HubUiHarness;
using HubPage = IPop.Web.Pages.Hub;

namespace IPop.Tests;

/// BIGIS 359 review: the composer keeps each view's unsent text and files apart, also while something is in flight,
/// and the page handles links, reading and leaving.
public class HubUiTests
{
    // ── Composer ──

    private static (IRenderedComponent<HubComposer> Cut, HubSession S) Composer(H h)
    {
        var s = h.Session();
        var cut = h.Ctx.Render<HubComposer>(p => p.AddCascadingValue(s));
        return (cut, s);
    }

    private static HubUploads Uploads(H h) =>
        ((DotNetObjectReference<HubUploads>)h.Ctx.JSInterop.Invocations["ipopHubUpload.register"].Last().Arguments[1]!).Value;

    private static Guid Attach(H h, IRenderedComponent<HubComposer> cut, string name)
    {
        var id = Guid.NewGuid();
        var uploads = Uploads(h);
        cut.InvokeAsync(() =>
        {
            uploads.OnFileAdded(new HubUploads.Added(id.ToString(), name, 10, "application/pdf", null, "picked", null));
            uploads.OnFileDone(id.ToString(), new(id, name, "application/pdf", 10, "/x"));
        }).GetAwaiter().GetResult();
        return id;
    }

    private static string Box(IRenderedComponent<HubComposer> cut) => cut.Find("#hb-compose").GetAttribute("value") ?? "";
    private static void Type(IRenderedComponent<HubComposer> cut, string text) => cut.Find("#hb-compose").Input(text);
    private static void Press(IRenderedComponent<HubComposer> cut, string css) => cut.Find(css).Click();
    private static Task Open(IRenderedComponent<HubComposer> cut, HubSession s, Guid id) => cut.InvokeAsync(() => s.OpenFocus(id));
    private static Task Back(IRenderedComponent<HubComposer> cut, HubSession s) => cut.InvokeAsync(s.BackFocus);
    private static List<string> Posted(H h) => h.Calls.Where(c => c.Method == "POST" && c.Path.EndsWith("/posts")).Select(c => c.Body).ToList();

    [Fact]
    public async Task Text_and_files_stay_with_the_view_they_were_added_in()
    {
        using var h = new H();
        var reply = h.Add(null, "First.");
        var (cut, s) = Composer(h);

        await Open(cut, s, reply.Id);
        Type(cut, "only for this reply");
        var file = Attach(h, cut, "reply.pdf");
        await Back(cut, s);

        Assert.Equal("", Box(cut));
        Assert.DoesNotContain("reply.pdf", cut.Markup);
        Type(cut, "for the topic");
        Press(cut, ".hb-btn.pri");
        cut.WaitForAssertion(() => Assert.Single(Posted(h)));
        Assert.DoesNotContain(file.ToString(), Posted(h)[0]);          // the other view's file doesn't ride along

        await Open(cut, s, reply.Id);
        Assert.Equal("only for this reply", Box(cut));
        Assert.Contains("reply.pdf", cut.Markup);
        Press(cut, ".hb-btn.pri");
        cut.WaitForAssertion(() => Assert.Equal(2, Posted(h).Count));
        Assert.Contains(file.ToString(), Posted(h)[1]);
    }

    [Fact]
    public async Task A_reply_still_sending_after_Back_leaves_the_other_views_text_and_files()
    {
        using var h = new H();
        var reply = h.Add(null, "First.");
        var (cut, s) = Composer(h);
        await Open(cut, s, reply.Id);
        Type(cut, "slow reply");
        var sent = Attach(h, cut, "sent.pdf");
        var network = h.Hold("POST", "/posts");

        Press(cut, ".hb-btn.pri");
        await Back(cut, s);
        Type(cut, "typed meanwhile");
        var kept = Attach(h, cut, "kept.pdf");
        network.SetResult();

        cut.WaitForAssertion(() => Assert.Contains("Posted.", h.Ctx.Services.GetRequiredService<ToastService>().Active.Select(t => t.Message).FirstOrDefault()?[..7]));
        Assert.Equal("typed meanwhile", Box(cut));
        Assert.Contains("kept.pdf", cut.Markup);
        Assert.Contains(sent.ToString(), Posted(h)[0]);
        Assert.DoesNotContain(kept.ToString(), Posted(h)[0]);
        await Open(cut, s, reply.Id);
        Assert.Equal("", Box(cut));
        Assert.DoesNotContain("sent.pdf", cut.Markup);
    }

    [Fact]
    public async Task Invite_and_post_sends_the_draft_it_was_pressed_for_even_after_Back()
    {
        using var h = new H();
        var reply = h.Add(null, "First.");
        var (cut, s) = Composer(h);
        Type(cut, "unsent topic draft");
        await Open(cut, s, reply.Id);
        Type(cut, $"@[Lina](u:{H.Lina.Id}) please check");
        Press(cut, ".hb-btn.pri");                                     // → "Invite Lina?"
        cut.WaitForElement(".hb-invprompt");
        var network = h.Hold("POST", "/members");

        Press(cut, ".hb-invprompt .hb-btn.pri");
        await Back(cut, s);
        network.SetResult();

        cut.WaitForAssertion(() => Assert.Single(Posted(h)));
        Assert.Contains("please check", Posted(h)[0]);
        Assert.Contains(reply.Id.ToString(), Posted(h)[0]);
        Assert.DoesNotContain("unsent topic draft", Posted(h)[0]);
        Assert.Equal("unsent topic draft", Box(cut));
    }

    [Fact]
    public async Task Back_while_the_invite_prompt_looks_the_person_up_does_not_crash()
    {
        using var h = new H();
        var reply = h.Add(null, "First.");
        var (cut, s) = Composer(h);
        await Open(cut, s, reply.Id);
        Type(cut, $"@[Lina](u:{H.Lina.Id}) please check");
        var network = h.Hold("GET", "/api/hub/directory");

        Press(cut, ".hb-btn.pri");
        await Back(cut, s);
        network.SetResult();
        await Task.Delay(300);

        Assert.False(h.Ctx.Renderer.UnhandledException.IsCompleted,
            h.Ctx.Renderer.UnhandledException.IsCompleted ? h.Ctx.Renderer.UnhandledException.Result.ToString() : "");
        Assert.Empty(cut.FindAll(".hb-invprompt"));
    }

    // ── Page ──

    private static IRenderedComponent<HubPage> Page(H h, string? query = null)
    {
        h.Ctx.Services.GetRequiredService<NavigationManager>().NavigateTo($"hub/{h.TopicId}{query}");
        return h.Ctx.Render<HubPage>(p => p.Add(x => x.Id, h.TopicId));
    }

    private static Task LiveChange(IRenderedComponent<HubPage> cut, Guid topic)
    {
        Task? running = null;
        return cut.InvokeAsync(() => { running = (Task)typeof(HubPage).GetMethod("OnLiveAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(cut.Instance, [topic])!; })
            .ContinueWith(_ => { });
    }

    private static List<string> Flashed(H h) => h.Ctx.JSInterop.Invocations.Where(i => i.Identifier == "ipopHub.after").Select(i => (string)i.Arguments[0]!).ToList();

    [Fact]
    public void A_topic_opened_straight_from_its_address_is_marked_read()
    {
        using var h = new H();
        h.Add(null, "New one.", isNew: true);
        var network = h.Hold("GET", $"/api/hub/topics/{h.TopicId}");   // the page is "attentive" before the topic arrives

        var cut = Page(h);
        network.SetResult();

        cut.WaitForAssertion(() => Assert.Equal(1, h.Count("POST", "/read")));
    }

    [Fact]
    public async Task The_New_pill_survives_the_reload_that_follows_reading()
    {
        using var h = new H();
        var reply = h.Add(null, "New one.", isNew: true);
        var cut = Page(h);
        cut.WaitForElement(".hb-pill.new.tiny");

        h.Posts[h.Posts.IndexOf(reply)] = reply with { IsNew = false, Body = "Read by now." };   // what the server says after "read"
        await LiveChange(cut, h.TopicId);

        cut.WaitForAssertion(() => Assert.Contains("Read by now.", cut.Markup));
        Assert.NotEmpty(cut.FindAll(".hb-pill.new.tiny"));
    }

    [Fact]
    public void A_second_link_to_the_same_topic_jumps_to_the_new_post()
    {
        using var h = new H();
        var first = h.Add(null, "First.");
        var second = h.Add(null, "Second.");
        var cut = Page(h, $"?p={first.Id}");
        cut.WaitForAssertion(() => Assert.Contains(first.Id.ToString(), Flashed(h)));

        h.Ctx.Services.GetRequiredService<NavigationManager>().NavigateTo($"hub/{h.TopicId}?p={second.Id}");

        cut.WaitForAssertion(() => Assert.Contains(second.Id.ToString(), Flashed(h)));
        Assert.Contains("hb2-hl", cut.Find($"[data-post=\"{second.Id}\"]").ClassName);
        Assert.DoesNotContain("?p=", h.Ctx.Services.GetRequiredService<NavigationManager>().Uri);
    }

    [Fact]
    public async Task A_link_that_arrives_before_its_post_waits_for_the_reload()
    {
        using var h = new H();
        h.Add(null, "First.");
        var cut = Page(h);
        cut.WaitForAssertion(() => Assert.Contains("First.", cut.Markup));
        var late = h.Add(null, "Just posted.");                        // on the server, not yet in the open topic
        var network = h.Hold("GET", $"/api/hub/topics/{h.TopicId}");

        h.Ctx.Services.GetRequiredService<NavigationManager>().NavigateTo($"hub/{h.TopicId}?p={late.Id}");
        _ = LiveChange(cut, h.TopicId);                                // a "hubChanged" renders the page meanwhile
        await Task.Delay(300);

        Assert.DoesNotContain(h.Ctx.Services.GetRequiredService<ToastService>().Active, t => t.Message.Contains("isn't there"));
        network.SetResult();
        cut.WaitForAssertion(() => Assert.Contains(late.Id.ToString(), Flashed(h)));
        Assert.DoesNotContain(h.Ctx.Services.GetRequiredService<ToastService>().Active, t => t.Message.Contains("isn't there"));
    }

    [Fact]
    public async Task Being_removed_while_a_reply_is_open_brings_the_phone_bars_back()
    {
        using var h = new H();
        var reply = h.Add(null, "First.");
        h.Ctx.JSInterop.Setup<bool>("ipop.mobile.pushDetail", _ => true).SetResult(true);
        var cut = Page(h);
        cut.WaitForElement($"[data-post=\"{reply.Id}\"] .hb2-replies").Click();
        cut.WaitForElement(".hb2-focusview");

        h.Removed = true;
        await LiveChange(cut, h.TopicId);

        cut.WaitForElement(".hb-empty-st");                              // the gate
        cut.WaitForAssertion(() => Assert.Equal(false,
            h.Ctx.JSInterop.Invocations.Last(i => i.Identifier == "ipop.mobile.hideTabbar").Arguments[0]));
    }

    [Fact]
    public async Task The_focused_view_has_its_own_new_replies_button()
    {
        using var h = new H();
        var head = h.Add(null, "First.");
        var cut = Page(h);
        cut.WaitForElement($"[data-post=\"{head.Id}\"] .hb2-replies").Click();
        cut.WaitForElement(".hb2-focusview.on");

        var under = h.Add(head.Id, "Under it.", isNew: true);
        h.Add(null, "Elsewhere.", isNew: true);
        await LiveChange(cut, h.TopicId);

        cut.WaitForAssertion(() => Assert.Contains("1 new reply", cut.Find(".hb2-focusview.on .hb2-new").TextContent));
        cut.Find(".hb2-focusview.on .hb2-new").Click();
        cut.WaitForAssertion(() => Assert.Contains(under.Id.ToString(), Flashed(h)));
        Assert.NotEmpty(cut.FindAll(".hb2-focusview.on"));             // stays in the focused view
        Assert.Empty(cut.FindAll(".hb2-focusview.on .hb2-new"));
    }

    [Fact]
    public async Task Unsaved_edit_text_is_still_there_after_Back()
    {
        using var h = new H();
        var mine = h.Add(null, "My reply.", by: H.Me);
        var cut = Page(h);
        cut.WaitForElement($"[data-post=\"{mine.Id}\"] .hb2-replies").Click();
        void Edit()
        {
            cut.Find(".hb2-focusview.on [data-post] [aria-label=\"More\"]").Click();
            cut.FindAll(".hb2-focusview.on .hb-pop .hb-mi").Single(b => b.TextContent.Trim() == "Edit").Click();
        }
        cut.WaitForElement(".hb2-focusview.on");
        Edit();
        cut.Find("textarea[aria-label=\"Edit your post\"]").Input("half-written change");
        Assert.DoesNotContain("Ctrl+Enter", cut.Find(".hb-edit-post").TextContent);

        await cut.InvokeAsync(() => cut.Find(".hb2-focusview.on .hb2-back").Click());
        cut.WaitForElement($"[data-post=\"{mine.Id}\"] .hb2-replies").Click();
        cut.WaitForElement(".hb2-focusview.on");
        Edit();

        Assert.Equal("half-written change", cut.Find("textarea[aria-label=\"Edit your post\"]").GetAttribute("value"));
    }
}
