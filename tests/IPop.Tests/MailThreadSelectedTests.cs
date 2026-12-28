using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using IPop.Web.Components.Mail;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using WebMail = IPop.Web.Services;

namespace IPop.Tests;

/// BIGIS 104: the reading pane follows the message picked in the list. Hasby's reply (11:46) and Victor's answer to it
/// (11:54) are both unread; opening Hasby's must show Hasby on top and open, with Victor's newer reply not rendered
/// at all, so it is neither marked read nor given a read receipt.
public sealed class MailThreadSelectedTests
{
    private const string Me = "ME01";

    private static readonly DateTime T0 = new(2026, 12, 16, 4, 10, 0, DateTimeKind.Utc);

    private static MailDetail Mail(string nik, string name, int minute, Guid? root = null, string folder = "inbox") => new(
        Guid.NewGuid(), MailIds.Of(nik), name, nik, "Re: access server ubuntu", $"<p>from {name} at {minute}</p>", true, null,
        T0.AddMinutes(minute), null, root, 0, false, false, folder, null, null,
        [new WebMail.MailRecipient(MailIds.Of(Me), "Me", Me, "me@x.co", "to")], [], []);

    private static MailSummary Sum(MailDetail d) => new(d.Id, d.SenderId, d.SenderName, d.SenderNik, d.Subject, "snip", d.SentAt,
        d.IsRead, false, false, d.ThreadCount, d.ThreadRootId is null, d.ThreadRootId);

    private sealed class FakeApi(Func<string, object?> route) : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            var body = route(request.RequestUri!.PathAndQuery);
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json"),
                });
        }
    }

    /// Victor's thread, oldest to newest: root (Victor 11:10) → Hasby (11:46) → Victor's reply (11:54).
    private sealed record Thread(MailDetail Root, MailDetail Hasby, MailDetail Victor, FakeApi Api, BunitContext Ctx) : IDisposable
    {
        public void Dispose() => Ctx.Dispose();
    }

    private static Thread Build(Func<MailDetail, MailDetail, MailDetail, MailDetail[]>? extra = null)
    {
        var root = Mail("VIC", "Victor Santoso", 0) with { ThreadCount = 2 };
        var hasby = Mail("HAS", "Hasby Fachrul", 36, root.Id) with { InReplyToId = root.Id };
        var victor = Mail("VIC", "Victor Santoso", 44, root.Id) with { InReplyToId = hasby.Id };
        var all = new[] { root, hasby, victor }.Concat(extra?.Invoke(root, hasby, victor) ?? []).ToArray();
        var newestFirst = all.OrderByDescending(m => m.SentAt).ToList();
        var api = new FakeApi(url =>
            url.StartsWith($"/api/mail/threads/{root.Id}") ? new MailPaged<MailSummary>(newestFirst.Select(Sum).ToList(), newestFirst.Count, 1, 50)
            : all.FirstOrDefault(m => url == $"/api/mail/{m.Id}"));

        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(http); ctx.Services.AddSingleton(new IPop.Web.Services.MediaStream(auth, http));
        ctx.Services.AddSingleton(new WebMail.MailService(auth, http));
        ctx.Services.AddSingleton<MailReceiptsStore>();
        ctx.Services.AddSingleton<MailReadingPrefs>();
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddScoped<PhotoViewerState>();
        return new Thread(root, hasby, victor, api, ctx);
    }

    private static string[] Ids(IRenderedComponent<MailThreadStack> cut)
        => cut.FindAll(".thr-msg").Select(e => e.GetAttribute("data-thr-id")!).ToArray();

    private static string[] SeenMarkers(IRenderedComponent<MailThreadStack> cut)
        => cut.FindAll("[data-mail-seen]").Select(e => e.GetAttribute("data-mail-seen")!).ToArray();

    // ───────────── what is shown ─────────────

    [Fact]
    public void Opening_the_older_unread_message_shows_it_on_top_and_open_without_the_newer_reply()
    {
        using var t = Build();
        var cut = t.Ctx.Render<MailThreadStack>(p => p.Add(c => c.Detail, t.Hasby).Add(c => c.MyId, MailIds.Of(Me)));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".thr-msg").Count));

        Assert.Equal([t.Hasby.Id.ToString(), t.Root.Id.ToString()], Ids(cut));
        var top = cut.FindAll(".thr-msg")[0];
        Assert.Contains("newest", top.ClassList);
        Assert.Contains("open", top.ClassList);
        Assert.Contains("from Hasby Fachrul", top.QuerySelector(".thr-body")!.TextContent);
        Assert.Contains("collapsed", cut.FindAll(".thr-msg")[1].ClassList);   // earlier ones stay folded as before
        Assert.Equal("Earlier · 1 message", cut.Find(".thr-earlier").TextContent.Trim());
        Assert.DoesNotContain("at 44", cut.Markup);   // Victor's newer reply is not in the page at all
        Assert.Equal(2, cut.Instance.ShownCount);
    }

    [Fact]
    public void The_newer_reply_is_never_fetched_marked_read_or_given_a_read_receipt()
    {
        using var t = Build();
        var cut = t.Ctx.Render<MailThreadStack>(p => p.Add(c => c.Detail, t.Hasby).Add(c => c.MyId, MailIds.Of(Me)));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".thr-msg").Count));
        cut.Render();

        // Only the selected message may record a receipt; the hidden reply carries no data-mail-seen marker at all.
        Assert.Equal([t.Hasby.Id.ToString()], SeenMarkers(cut));
        Assert.DoesNotContain(t.Api.Calls, c => c.Contains(t.Victor.Id.ToString()));
        Assert.DoesNotContain(t.Api.Calls, c => c.StartsWith("POST") && (c.EndsWith("/read") || c.EndsWith("/seen")));
    }

    [Fact]
    public void Opening_the_newer_message_shows_the_whole_thread_as_usual()
    {
        using var t = Build();
        var cut = t.Ctx.Render<MailThreadStack>(p => p.Add(c => c.Detail, t.Victor).Add(c => c.MyId, MailIds.Of(Me)));
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll(".thr-msg").Count));
        Assert.Equal([t.Victor.Id.ToString(), t.Hasby.Id.ToString(), t.Root.Id.ToString()], Ids(cut));
        Assert.Equal("Earlier · 2 messages", cut.Find(".thr-earlier").TextContent.Trim());
        Assert.Equal(3, cut.Instance.ShownCount);
    }

    [Fact]
    public void Opening_the_thread_root_shows_only_the_root_with_no_earlier_divider()
    {
        using var t = Build();
        var cut = t.Ctx.Render<MailThreadStack>(p => p.Add(c => c.Detail, t.Root).Add(c => c.MyId, MailIds.Of(Me)));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".thr-msg.newest.open .mrd-body")));
        Assert.Equal([t.Root.Id.ToString()], Ids(cut));
        Assert.Empty(cut.FindAll(".thr-earlier"));
        Assert.Empty(cut.FindAll(".thr-older"));   // no "Load older messages" for what is merely hidden-newer
        Assert.Equal(1, cut.Instance.ShownCount);
    }

    [Fact]
    public void Picking_another_message_of_the_same_thread_moves_the_top_to_that_message()
    {
        using var t = Build();
        var cut = t.Ctx.Render<MailThreadStack>(p => p.Add(c => c.Detail, t.Hasby).Add(c => c.MyId, MailIds.Of(Me)));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".thr-msg").Count));

        cut.Render(p => p.Add(c => c.Detail, t.Victor).Add(c => c.MyId, MailIds.Of(Me)));
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll(".thr-msg").Count));
        Assert.Equal(t.Victor.Id.ToString(), Ids(cut)[0]);

        cut.Render(p => p.Add(c => c.Detail, t.Root).Add(c => c.MyId, MailIds.Of(Me)));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".thr-msg")));
        Assert.Equal(t.Root.Id.ToString(), Ids(cut)[0]);
    }

    // ───────────── after the reader's own reply ─────────────

    [Fact]
    public async Task After_my_own_reply_it_joins_the_stack_but_other_peoples_newer_replies_stay_hidden()
    {
        // I answer Hasby's message at 12:00 while Victor's 11:54 reply (unread) exists: Hasby, then my reply on top.
        var mine = Mail(Me, "Me", 50);
        using var t = Build((root, hasby, _) => [mine with { ThreadRootId = root.Id, InReplyToId = hasby.Id, Folder = "sent" }]);
        var cut = t.Ctx.Render<MailThreadStack>(p => p.Add(c => c.Detail, t.Hasby).Add(c => c.MyId, MailIds.Of(Me)));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".thr-msg").Count));

        await cut.InvokeAsync(() => cut.Instance.ReloadAsync(expandLatest: true));
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll(".thr-msg").Count));
        Assert.Equal([mine.Id.ToString(), t.Hasby.Id.ToString(), t.Root.Id.ToString()], Ids(cut));
        Assert.DoesNotContain(t.Api.Calls, c => c.Contains(t.Victor.Id.ToString()));
    }

    // ───────────── Reply / Reply all / Forward follow the selection ─────────────

    [Fact]
    public async Task Quick_reply_and_the_toolbar_target_the_selected_message_not_the_newer_reply()
    {
        using var t = Build();
        MailReplyStart? sent = null;
        var cut = t.Ctx.Render<MailThreadStack>(p => p.Add(c => c.Detail, t.Hasby).Add(c => c.MyId, MailIds.Of(Me))
            .Add(c => c.QuickSend, s => { sent = s; return Task.FromResult(true); }));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".thr-msg").Count));
        Assert.Equal(t.Hasby.Id, cut.Instance.Newest.Id);   // what the toolbar and header act on

        await cut.InvokeAsync(() => cut.Instance.OpenQuickReplyAsync(null, true));
        cut.Find("textarea#mail-quick-reply-text").Input("ok");
        cut.Find("button.mqr-send").Click();
        cut.WaitForAssertion(() => Assert.Equal(t.Hasby.Id, sent?.Target.Id));
    }

    [Fact]
    public async Task An_open_quick_reply_keeps_its_text_but_answers_the_newly_picked_message()
    {
        using var t = Build();
        MailReplyStart? sent = null;
        var cut = t.Ctx.Render<MailThreadStack>(p => p.Add(c => c.Detail, t.Victor).Add(c => c.MyId, MailIds.Of(Me))
            .Add(c => c.QuickSend, s => { sent = s; return Task.FromResult(true); }));
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll(".thr-msg").Count));

        // The ↩ on the older message names it as the target; text typed for the conversation.
        await cut.InvokeAsync(() => cut.Instance.OpenQuickReplyAsync(null, false));
        cut.Find("textarea#mail-quick-reply-text").Input("draft text");

        // The reader picks Hasby's message in the list: same conversation, so the text stays, the target follows the pick.
        cut.Render(p => p.Add(c => c.Detail, t.Hasby).Add(c => c.MyId, MailIds.Of(Me))
            .Add(c => c.QuickSend, s => { sent = s; return Task.FromResult(true); }));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".thr-msg").Count));
        Assert.Equal("draft text", cut.Find("textarea#mail-quick-reply-text").GetAttribute("value") ?? cut.Find("textarea#mail-quick-reply-text").TextContent);

        cut.Find("button.mqr-send").Click();
        cut.WaitForAssertion(() => Assert.Equal(t.Hasby.Id, sent?.Target.Id));
        Assert.Equal("draft text", sent!.Text);
    }

    // ───────────── the window itself ─────────────

    private static MailSummary S(string nik, int minute) => Sum(Mail(nik, nik, minute));

    [Fact]
    public void Window_drops_only_what_is_newer_than_the_selected_message()
    {
        var c = S("C", 3); var b = S("B", 2); var a = S("A", 1);
        var (shown, hidden) = MailThreadWindow.From([c, b, a], b.Id);
        Assert.Equal([b, a], shown);
        Assert.Equal(1, hidden);

        (shown, hidden) = MailThreadWindow.From([c, b, a], c.Id);
        Assert.Equal([c, b, a], shown);
        Assert.Equal(0, hidden);

        (shown, hidden) = MailThreadWindow.From([c, b, a], a.Id);
        Assert.Equal([a], shown);
        Assert.Equal(2, hidden);
    }

    [Fact]
    public void Window_keeps_everything_when_the_selected_message_is_not_in_the_thread()
    {
        var c = S("C", 3); var b = S("B", 2);
        var (shown, hidden) = MailThreadWindow.From([c, b], Guid.NewGuid());
        Assert.Equal([c, b], shown);
        Assert.Equal(0, hidden);
    }

    [Fact]
    public void Window_keeps_my_own_newer_messages_only_after_I_replied()
    {
        var mine = S(Me, 4); var c = S("C", 3); var b = S("B", 2); var a = S("A", 1);
        var thread = new[] { mine, c, b, a };

        var (plain, hiddenPlain) = MailThreadWindow.From(thread, b.Id, keepMine: false, MailIds.Of(Me));
        Assert.Equal([b, a], plain);
        Assert.Equal(2, hiddenPlain);

        var (after, hiddenAfter) = MailThreadWindow.From(thread, b.Id, keepMine: true, MailIds.Of(Me));
        Assert.Equal([mine, b, a], after);
        Assert.Equal(1, hiddenAfter);
    }
}
