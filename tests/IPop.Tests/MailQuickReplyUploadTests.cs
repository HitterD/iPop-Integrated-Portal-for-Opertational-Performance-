using System.Net;
using Bunit;
using IPop.Web.Components.Mail;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using WebMail = IPop.Web.Services;

namespace IPop.Tests;

/// The inline reply stays on screen while the person moves between conversations, so an upload must stay with the
/// conversation it was started in (item 937).
public sealed class MailQuickReplyUploadTests
{
    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static MailDetail Mail(string subject) => new(
        Guid.NewGuid(), MailIds.Of("S1"), "Sender", "S1", subject, "<p>body</p>", true, null,
        DateTime.UtcNow, null, null, 0, false, true, "inbox", null, null,
        [new WebMail.MailRecipient(MailIds.Of("ME01"), "Me", "ME01", "me@x.co", "to")], [], []);

    private static MailAttachment File(string name) => new(Guid.NewGuid(), name, 100, "application/pdf", null);

    private sealed class Pane : IDisposable
    {
        public BunitContext Ctx { get; } = new();
        public ToastService Toasts { get; } = new();
        public JSRuntimeInvocationHandler<MailUploadBridge.Result?> Upload { get; }
        public IRenderedComponent<MailQuickReply> Cut { get; }
        public List<MailReplyStart> Sent { get; } = [];
        public List<MailReplyStart> Full { get; } = [];
        public TaskCompletionSource<bool>? SendGate { get; set; }

        public Pane(MailDetail first)
        {
            Ctx.JSInterop.Mode = JSRuntimeMode.Loose;
            Upload = Ctx.JSInterop.Setup<MailUploadBridge.Result?>("ipop.mailUploadInput", _ => true);
            var http = new HttpClient(new Offline()) { BaseAddress = new Uri("http://localhost/") };
            var auth = new AuthState(http, Ctx.JSInterop.JSRuntime);
            Ctx.Services.AddSingleton(auth);
            Ctx.Services.AddSingleton(http);
            Ctx.Services.AddSingleton(new IPop.Web.Services.MediaStream(auth, http));
            Ctx.Services.AddSingleton(new WebMail.MailService(auth, http));
            Ctx.Services.AddSingleton(Toasts);
            Ctx.Services.AddScoped<PhotoViewerState>();
            Cut = Ctx.Render<MailQuickReply>(p => p.Add(c => c.Newest, first).Add(c => c.Detail, first).Add(c => c.MyId, MailIds.Of("ME01"))
                .Add(c => c.Send, s => { Sent.Add(s); return SendGate?.Task ?? Task.FromResult(true); }).Add(c => c.OnOpenFull, s => Full.Add(s)));
            Open();
        }

        public void Open()
        {
            Cut.WaitForAssertion(() => Cut.Find("button.mqr-in").Click());
            Cut.WaitForElement("#mail-quick-reply");
        }

        public void Show(MailDetail d)
        {
            Cut.Render(p => p.Add(c => c.Newest, d).Add(c => c.Detail, d));
            Open();
        }

        public MailUploadBridge Pick(string name)
        {
            var before = Started;
            _ = Cut.InvokeAsync(() => Cut.FindComponent<InputFile>().Instance.OnChange.InvokeAsync(new InputFileChangeEventArgs([])));
            Cut.WaitForState(() => Started > before);
            var bridge = Ctx.JSInterop.Invocations["ipop.mailUploadInput"].Last().Arguments
                .OfType<Microsoft.JSInterop.DotNetObjectReference<MailUploadBridge>>().Single().Value;
            Cut.InvokeAsync(() => bridge.Queue([new MailUploadList.Planned(name, 100, null)]));
            return bridge;
        }

        public int Started => Ctx.JSInterop.Invocations.Count(i => i.Identifier == "ipop.mailUploadInput");
        public int Cancelled => Ctx.JSInterop.Invocations.Count(i => i.Identifier == "ipop.mailCancelUpload");
        public string[] Chips => Cut.FindAll(".mac .mac-n").Select(e => e.TextContent).ToArray();
        public void Dispose() => Ctx.Dispose();
    }

    [Fact]
    public void A_file_of_the_first_conversation_never_shows_in_the_second_and_is_there_on_return()
    {
        var (a, b) = (Mail("A"), Mail("B"));
        using var p = new Pane(a);
        var first = p.Pick("a.pdf");
        p.Show(b);
        Assert.Empty(p.Chips);
        p.Pick("b.pdf");

        p.Cut.InvokeAsync(() => first.FileDone(0, File("a.pdf"), null)); // A's file arrives while B is on screen
        Assert.Equal(["b.pdf"], p.Chips);
        Assert.Single(p.Cut.FindAll(".mac.up"));

        p.Show(a);
        p.Cut.WaitForAssertion(() => Assert.Equal(["a.pdf"], p.Chips));
        Assert.Empty(p.Cut.FindAll(".mac.up"));
        Assert.Equal(0, p.Cancelled);
    }

    [Fact]
    public void Send_waits_only_for_the_files_of_its_own_conversation()
    {
        var (a, b) = (Mail("A"), Mail("B"));
        using var p = new Pane(a);
        p.Pick("a.pdf");
        Assert.True(p.Cut.Find(".mqr-send").HasAttribute("disabled"));
        p.Show(b);
        p.Cut.Find("#mail-quick-reply-text").Input("hello");
        p.Cut.Find(".mqr-send").Click();
        Assert.Empty(Assert.Single(p.Sent).Attachments);
    }

    [Fact]
    public void Open_full_editor_waits_instead_of_losing_the_file()
    {
        using var p = new Pane(Mail("A"));
        var up = p.Pick("a.pdf");
        p.Cut.Find(".mqr-open").Click();
        Assert.Empty(p.Full);
        Assert.Contains("upload", Assert.Single(p.Toasts.Active).Message);

        p.Cut.InvokeAsync(() => up.FileDone(0, File("a.pdf"), null));
        p.Cut.Find(".mqr-open").Click();
        p.Cut.WaitForAssertion(() => Assert.Equal("a.pdf", Assert.Single(Assert.Single(p.Full).Attachments).FileName));
    }

    [Fact]
    public async Task A_reply_that_goes_out_after_moving_on_leaves_the_other_conversations_files_alone()
    {
        var (a, b) = (Mail("A"), Mail("B"));
        using var p = new Pane(a) { SendGate = new() };
        p.Cut.Find("#mail-quick-reply-text").Input("hello");
        p.Cut.Find(".mqr-send").Click();
        p.Show(b);
        var up = p.Pick("b.pdf");
        await p.Cut.InvokeAsync(() => up.FileDone(0, File("b.pdf"), null));

        await p.Cut.InvokeAsync(() => p.SendGate!.SetResult(true));

        Assert.Equal(["b.pdf"], p.Chips);
    }

    [Fact]
    public async Task Leaving_Mail_ends_every_upload_and_says_which_file_did_not_make_it()
    {
        using var p = new Pane(Mail("A"));
        p.Pick("a.pdf");
        p.Show(Mail("B"));
        await p.Cut.InvokeAsync(() => p.Cut.Instance.DisposeAsync().AsTask());
        Assert.Equal(1, p.Cancelled);
        Assert.Contains("a.pdf", Assert.Single(p.Toasts.Active).Message);
    }
}
