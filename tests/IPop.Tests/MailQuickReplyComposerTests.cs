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

/// Mail compose round (BIGIS 56, mockup ipop-mail-compose): one inline composer for Reply / Reply all / Forward,
/// To / Cc chips the person can edit, the upload list that makes Send wait, and the attachment chips.
public sealed class MailQuickReplyComposerTests
{
    private const string Me = "ME01";

    private static WebMail.MailRecipient R(string nik, string name, string type) => new(MailIds.Of(nik), name, nik, $"{nik}@x.co", type);

    private static MailDetail Mail(params WebMail.MailRecipient[] r) => new(
        Guid.NewGuid(), MailIds.Of("S1"), "Sender", "S1", "Budget", "<p>body</p>", true, null,
        DateTime.UtcNow, null, null, 0, false, true, "inbox", null, null, r, [], []);

    private sealed class FakeApi : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static BunitContext Ctx()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(new FakeApi()) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(new IPop.Web.Services.MediaStream(auth, http));
        ctx.Services.AddSingleton(new WebMail.MailService(auth, http));
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddScoped<PhotoViewerState>();
        return ctx;
    }

    private static IRenderedComponent<MailQuickReply> Open(BunitContext ctx, MailDetail d, Func<MailReplyStart, Task<bool>>? send = null)
    {
        var cut = ctx.Render<MailQuickReply>(p => p.Add(c => c.Newest, d).Add(c => c.Detail, d).Add(c => c.MyId, MailIds.Of(Me)).Add(c => c.Send, send));
        cut.Find("button.mqr-in").Click();
        cut.WaitForElement("#mail-quick-reply");
        return cut;
    }

    private static string Chips(IRenderedComponent<MailQuickReply> cut, string row) =>
        string.Join("|", cut.FindAll($".mqr-rr[data-row={row}] .mqr-pc > button").Select(b => b.GetAttribute("aria-label")!["Remove ".Length..]));

    private static void Mode(IRenderedComponent<MailQuickReply> cut, string label) =>
        cut.FindAll("button.mqr-mode").Single(b => b.TextContent.Trim() == label).Click();

    [Fact]
    public void Reply_all_puts_the_sender_in_To_and_everyone_else_in_Cc_without_my_own_address()
    {
        using var ctx = Ctx();
        var cut = Open(ctx, Mail(R(Me, "Me", "to"), R("T2", "Tini", "to"), R("C1", "Cici", "cc"), R("B1", "Hidden", "bcc")));
        Assert.Equal("Sender", Chips(cut, "To"));
        Assert.Empty(cut.FindAll(".mqr-rr[data-row=Cc]"));
        Mode(cut, "Reply all");
        Assert.Equal("Sender", Chips(cut, "To"));
        Assert.Equal("Tini|Cici", Chips(cut, "Cc"));
        Assert.DoesNotContain("Me", Chips(cut, "Cc").Split('|'));
        Assert.Contains("+2 in Cc", cut.Find(".mqr-flash").TextContent);
    }

    [Fact]
    public void Switching_mode_keeps_the_text_and_remembers_a_removed_person()
    {
        using var ctx = Ctx();
        var cut = Open(ctx, Mail(R(Me, "Me", "to"), R("T2", "Tini", "to"), R("C1", "Cici", "cc")));
        cut.Find("textarea#mail-quick-reply-text").Input("jangan hilang");
        Mode(cut, "Reply all");
        cut.FindAll(".mqr-rr[data-row=Cc] .mqr-pc button").First(b => b.GetAttribute("aria-label")!.Contains("Tini")).Click();
        Mode(cut, "Reply");
        Mode(cut, "Reply all");
        Assert.Equal("Cici", Chips(cut, "Cc"));   // Tini was taken off by the person and stays off
        Assert.Equal("jangan hilang", cut.Find("textarea#mail-quick-reply-text").GetAttribute("value"));
    }

    [Fact]
    public void Reply_all_that_adds_nobody_says_so_instead_of_staying_silent()
    {
        using var ctx = Ctx();
        var cut = Open(ctx, Mail(R(Me, "Me", "to")));
        Mode(cut, "Reply all");
        Assert.Contains("nobody else", cut.Find(".mqr-flash").TextContent);
        Assert.Equal("Reply all", cut.Find("button.mqr-mode.on").TextContent.Trim());
    }

    [Fact]
    public void Send_hands_over_the_people_as_edited_and_the_mode()
    {
        using var ctx = Ctx();
        MailReplyStart? sent = null;
        var cut = Open(ctx, Mail(R(Me, "Me", "to"), R("T2", "Tini", "to"), R("C1", "Cici", "cc")), s => { sent = s; return Task.FromResult(true); });
        Mode(cut, "Reply all");
        cut.FindAll(".mqr-rr[data-row=Cc] .mqr-pc button").First(b => b.GetAttribute("aria-label")!.Contains("Tini")).Click();
        cut.Find("textarea#mail-quick-reply-text").Input("ok");
        cut.Find("button.mqr-send").Click();
        cut.WaitForAssertion(() => Assert.NotNull(sent));
        Assert.Equal(MailReplyMode.ReplyAll, sent!.Mode);
        Assert.Equal(["S1"], sent.To!.Select(r => r.Nik));
        Assert.Equal(["C1"], sent.Cc!.Select(r => r.Nik));
        var req = MailAddressing.QuickReply(sent.Target, sent.Text, sent.To!, sent.Cc!, sent.Bcc!, null);
        Assert.Equal([MailIds.Key("C1")], req.Cc);
    }

    [Fact]
    public void Forward_starts_with_nobody_and_will_not_send_without_a_recipient()
    {
        using var ctx = Ctx();
        var called = false;
        var cut = Open(ctx, Mail(R(Me, "Me", "to")), _ => { called = true; return Task.FromResult(true); });
        Mode(cut, "Forward");
        Assert.Equal("", Chips(cut, "To"));
        cut.Find("textarea#mail-quick-reply-text").Input("FYI");
        cut.Find("button.mqr-send").Click();
        Assert.False(called);
        Assert.Contains("Add a recipient", cut.Find(".mqr-flash").TextContent);
    }

    [Fact]
    public void Reply_all_reaches_more_for_a_group_or_unlisted_people_but_not_for_mass_mail()
    {
        var one = Mail(R(Me, "Me", "to"));
        Assert.False(MailAddressing.ReplyAllReachesMore(one, MailIds.Of(Me)));
        var group = one with { RecipientGroups = [new RecipientGroupCount("to", "shared", Guid.NewGuid(), "ICT", 12)] };
        Assert.True(MailAddressing.ReplyAllReachesMore(group, MailIds.Of(Me)));
        Assert.True(MailAddressing.ReplyAllReachesMore(one with { RecipientTotal = 80 }, MailIds.Of(Me)));
        Assert.False(MailAddressing.ReplyAllReachesMore(group with { CanReplyAll = false }, MailIds.Of(Me)));
    }

    [Fact]
    public void Upload_list_tracks_each_file_and_makes_Send_wait_until_none_is_uploading()
    {
        var list = new MailUploadList();
        list.Queue([new("a.pdf", 1000, null), new("b.pdf", 1000, null), new("dir", 0, "Folders can't be attached."), new("c.pdf", 1000, "Over the 20-file limit.")]);
        Assert.Equal(2, list.FailedCount);
        Assert.True(list.Busy);
        list.Progress(0, 400);
        Assert.Equal(40, list.Items[0].Percent);
        list.Done(0, new MailAttachment(Guid.NewGuid(), "a.pdf", 1000, "application/pdf", null), null);
        Assert.True(list.Busy);
        list.Done(1, null, "Couldn't be uploaded.");
        Assert.False(list.Busy);
        Assert.Equal(["a.pdf"], list.Attached.Select(a => a.FileName));
        Assert.Equal(3, list.FailedCount);
        list.RemoveFailed();
        Assert.Single(list.Items);
    }

    [Fact]
    public void Attachment_chips_show_failed_files_with_a_summary_and_Remove_failed()
    {
        using var ctx = Ctx();
        var removed = false;
        var failed = new MailUploadItem("Rekaman.mp4", 612_000_000) { State = MailUploadState.Failed, Error = "Over 500 MB." };
        var uploading = new MailUploadItem("Rekap.xlsx", 1_800_000) { Percent = 64 };
        var done = new MailAttachment(Guid.NewGuid(), "Invoice.pdf", 183_000, "application/pdf", null);
        var cut = ctx.Render<MailAttachmentChips>(p => p.Add(c => c.Files, [done]).Add(c => c.InFlight, [uploading, failed])
            .Add(c => c.OnRemoveFailed, () => removed = true));
        Assert.Contains("1 not attached", cut.Find(".mac-sum").TextContent);
        Assert.Contains("Over 500 MB.", cut.Find(".mac.err").TextContent);
        Assert.Contains("Uploading 64%", cut.Find(".mac.up").TextContent);
        Assert.NotNull(cut.Find(".mac-main[title='Preview Invoice.pdf']"));
        cut.Find(".mac-sum button").Click();
        Assert.True(removed);
    }
}
