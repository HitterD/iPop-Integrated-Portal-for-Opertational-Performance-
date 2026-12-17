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

/// Mail audit 2026-12 (#4, #5, #10): the quick reply keeps its text per conversation, may go out with files only,
/// and the toolbar Reply answers the message that is on top (the selected one, BIGIS 104).
public sealed class MailQuickReplyAuditTests
{
    private const string Me = "ME01";

    private static MailDetail Mail(string senderNik = "S1", Guid? root = null) => new(
        Guid.NewGuid(), MailIds.Of(senderNik), "Sender", senderNik, "Budget", "<p>body</p>", true, null,
        DateTime.UtcNow, null, root, 0, false, true, "inbox", null, null,
        [new WebMail.MailRecipient(MailIds.Of(Me), "Me", Me, "me@x.co", "to")], [], []);

    private static MailSummary Sum(MailDetail d) => new(d.Id, d.SenderId, d.SenderName, d.SenderNik, d.Subject, "snip", d.SentAt,
        true, false, false, d.ThreadCount, d.ThreadRootId is null, d.ThreadRootId);

    private sealed class FakeApi(Func<string, object?> route) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = route(request.RequestUri!.PathAndQuery);
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json"),
                });
        }
    }

    private static async Task<BunitContext> CtxAsync(Func<string, object?> route, string? savedDraft = null)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        if (savedDraft is not null) ctx.JSInterop.Setup<string?>("ipopUserStore.get", _ => true).SetResult(savedDraft);
        var http = new HttpClient(new FakeApi(u => u == "/api/directory/me" ? new { nik = Me, name = "Me", email = "me@x.co", status = "active" } : route(u)))
        { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        await auth.LoadMeAsync();
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(http); ctx.Services.AddSingleton(new IPop.Web.Services.MediaStream(auth, http));
        ctx.Services.AddSingleton(new WebMail.MailService(auth, http));
        ctx.Services.AddSingleton<IPop.Web.Services.MailReceiptsStore>();
        ctx.Services.AddSingleton<IPop.Web.Services.MailReadingPrefs>();
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddScoped<PhotoViewerState>();
        return ctx;
    }

    [Fact]
    public async Task Typed_quick_reply_is_stored_per_conversation_and_comes_back_when_the_mail_is_opened_again()
    {
        var d = Mail();
        using (var ctx = await CtxAsync(_ => null))
        {
            var cut = ctx.Render<MailThreadStack>(p => p.Add(c => c.Detail, d).Add(c => c.MyId, MailIds.Of(Me)));
            cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".thr-msg")));
            cut.Find("button.mqr-in").Click();
            cut.Find("textarea#mail-quick-reply-text").Input("halo dulu");
            cut.WaitForAssertion(() => Assert.NotEmpty(ctx.JSInterop.Invocations["ipopUserStore.set"]), TimeSpan.FromSeconds(3));   // debounced ~500 ms
            var set = ctx.JSInterop.Invocations["ipopUserStore.set"].Last();
            Assert.Equal(Me, set.Arguments[0]);
            Assert.Equal($"mail.quickreply.{d.Id:N}", set.Arguments[1]);
            Assert.Equal("halo dulu", set.Arguments[2]);
        }

        using var again = await CtxAsync(_ => null, savedDraft: "halo dulu");
        var cut2 = again.Render<MailThreadStack>(p => p.Add(c => c.Detail, d).Add(c => c.MyId, MailIds.Of(Me)));
        cut2.WaitForAssertion(() => Assert.Single(cut2.FindAll("span.mqr-draft")));
        cut2.Find("button.mqr-in").Click();
        Assert.Equal("halo dulu", cut2.Find("textarea#mail-quick-reply-text").GetAttribute("value"));
    }

    [Fact]
    public async Task Leaving_the_box_saves_the_draft_at_once_without_waiting_for_the_debounce()
    {
        var d = Mail();
        using var ctx = await CtxAsync(_ => null);
        var cut = ctx.Render<MailThreadStack>(p => p.Add(c => c.Detail, d).Add(c => c.MyId, MailIds.Of(Me)));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".thr-msg")));
        cut.Find("button.mqr-in").Click();
        var box = cut.Find("textarea#mail-quick-reply-text");
        box.Input("cepat");
        box.Blur();
        cut.WaitForAssertion(() => Assert.Equal("cepat", ctx.JSInterop.Invocations["ipopUserStore.set"].Last().Arguments[2]), TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Sending_the_quick_reply_removes_its_stored_draft()
    {
        var d = Mail();
        using var ctx = await CtxAsync(_ => null);
        var cut = ctx.Render<MailThreadStack>(p => p.Add(c => c.Detail, d).Add(c => c.MyId, MailIds.Of(Me))
            .Add(c => c.QuickSend, _ => Task.FromResult(true)));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".thr-msg")));
        cut.Find("button.mqr-in").Click();
        cut.Find("textarea#mail-quick-reply-text").Input("kirim ini");
        cut.Find("button.mqr-send").Click();
        cut.WaitForAssertion(() => Assert.Contains(ctx.JSInterop.Invocations["ipopUserStore.remove"], i => (string)i.Arguments[1]! == $"mail.quickreply.{d.Id:N}"));
    }

    [Fact]
    public void Quick_reply_without_text_still_builds_a_valid_mail_with_the_quote()
    {
        var req = MailAddressing.QuickReply(Mail(), "   ", MailIds.Of(Me), false, [Guid.NewGuid()]);
        Assert.StartsWith("<p><br/></p>", req.Body);
        Assert.Contains("mail-quote", req.Body);
        Assert.Single(req.AttachmentIds!);
    }

    [Fact]
    public async Task Toolbar_reply_answers_the_selected_message_not_a_newer_reply()
    {
        var root = Mail("S1") with { ThreadCount = 2 };
        var newest = Mail("S2", root.Id) with { InReplyToId = root.Id, SentAt = DateTime.UtcNow.AddMinutes(5) };
        using var ctx = await CtxAsync(url =>
            url.StartsWith($"/api/mail/threads/{root.Id}") ? new MailPaged<MailSummary>([Sum(newest), Sum(root)], 2, 1, 50)
            : url == $"/api/mail/{newest.Id}" ? newest
            : url == $"/api/mail/{root.Id}" ? root : null);
        MailReplyStart? sent = null;
        var cut = ctx.Render<MailThreadStack>(p => p.Add(c => c.Detail, root).Add(c => c.MyId, MailIds.Of(Me))
            .Add(c => c.QuickSend, s => { sent = s; return Task.FromResult(true); }));
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".thr-msg.newest.open .mrd-body")));
        Assert.Single(cut.FindAll(".thr-msg"));   // the newer reply is not shown

        await cut.InvokeAsync(() => cut.Instance.OpenQuickReplyAsync(null, false));
        cut.Find("textarea#mail-quick-reply-text").Input("ok");
        cut.Find("button.mqr-send").Click();
        cut.WaitForAssertion(() => Assert.Equal(root.Id, sent?.Target.Id));
    }
}
