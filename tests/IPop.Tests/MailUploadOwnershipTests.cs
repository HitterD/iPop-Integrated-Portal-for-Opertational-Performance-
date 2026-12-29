using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using IPop.Web.Components.Mail;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// An attachment upload belongs to the message it was started in (item 937): it never lands in the next one, a closed or
/// discarded message ends it, a saved draft keeps what had arrived, and Send waits only for the message's own files.
/// The composer is one instance for the whole session, which is how a late upload used to cross over.
public sealed class MailUploadOwnershipTests
{
    /// <summary>The mail API: drafts are saved, and what each save carried is noted.</summary>
    private sealed class Api : HttpMessageHandler
    {
        public List<(string Method, string Path, string Body)> Calls { get; } = [];
        public TaskCompletionSource? NasGate { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
            lock (Calls) Calls.Add((req.Method.Method, path, body));
            if (path.StartsWith("/api/mail/drafts")) return Ok(new { success = true, mailId = Guid.NewGuid() });
            if (path == "/api/files/shares") return Ok(new[] { "share" });
            if (path == "/api/files") return Ok(new[] { new { path = "/share/nas.txt", name = "nas.txt", isDir = false, size = 3, mtime = 0 } });
            if (path == "/api/mail/attachments/from-nas")
            {
                if (NasGate is { } gate) await gate.Task;
                return Ok(new[] { new { id = Guid.NewGuid(), fileName = "nas.txt", sizeBytes = 3 } });
            }
            return new(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Ok(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

        public List<(string Method, string Path, string Body)> Drafts
        {
            get { lock (Calls) return Calls.Where(c => c.Path.StartsWith("/api/mail/drafts")).ToList(); }
        }
    }

    private sealed class Page : IDisposable
    {
        public BunitContext Ctx { get; } = new();
        public Api Api { get; } = new();
        public ToastService Toasts { get; } = new();
        public JSRuntimeInvocationHandler<MailUploadBridge.Result?> Upload { get; }
        public IRenderedComponent<MailComposer> Cut { get; }

        public Page()
        {
            Ctx.JSInterop.Mode = JSRuntimeMode.Loose;
            Upload = Ctx.JSInterop.Setup<MailUploadBridge.Result?>("ipop.mailUploadInput", _ => true);
            var http = new HttpClient(Api) { BaseAddress = new Uri("http://localhost/") };
            var auth = new AuthState(http, Ctx.JSInterop.JSRuntime);
            Ctx.Services.AddSingleton(auth);
            Ctx.Services.AddSingleton(http);
            Ctx.Services.AddSingleton(new MailService(auth, http));
            Ctx.Services.AddSingleton(Toasts);
            Ctx.Services.AddSingleton<MailTagService>();
            Ctx.Services.AddSingleton<IPop.Web.Services.MediaStream>();
            Ctx.Services.AddSingleton(new PhoneState(Ctx.JSInterop.JSRuntime));
            Ctx.Services.AddSingleton(new ConfirmService());
            Ctx.Services.AddScoped<OverlayStack>();
            Ctx.Services.AddScoped<PhotoViewerState>();
            Cut = Ctx.Render<MailComposer>();
            Open("First");
        }

        public void Open(string subject) => Cut.InvokeAsync(() => Cut.Instance.OpenNew(initialSubject: subject)).GetAwaiter().GetResult();

        /// <summary>A file was chosen; the browser is now uploading it. Returns what the browser calls back on.</summary>
        public MailUploadBridge Pick(params string[] names)
        {
            var input = Cut.FindComponents<InputFile>().First(i => i.Markup.Contains("mc-file-input"));
            _ = Cut.InvokeAsync(() => input.Instance.OnChange.InvokeAsync(new InputFileChangeEventArgs([])));
            Cut.WaitForState(() => Started > 0);
            var args = Ctx.JSInterop.Invocations["ipop.mailUploadInput"].Last().Arguments;
            var bridge = args.OfType<Microsoft.JSInterop.DotNetObjectReference<MailUploadBridge>>().Single().Value;
            Cut.InvokeAsync(() => bridge.Queue(names.Select(n => new MailUploadList.Planned(n, 100, null)).ToArray()));
            return bridge;
        }

        public int Started => Ctx.JSInterop.Invocations.Count(i => i.Identifier == "ipop.mailUploadInput");
        public int Cancelled => Ctx.JSInterop.Invocations.Count(i => i.Identifier == "ipop.mailCancelUpload");
        /// <summary>The browser reports each file and then the whole batch. (Every upload still waiting gets this answer.)</summary>
        public void Finish(MailUploadBridge bridge, MailAttachment file) => Cut.InvokeAsync(() =>
        {
            bridge.FileDone(0, file, null);
            Upload.SetResult(new([file], []));
        }).GetAwaiter().GetResult();
        public string[] Chips => Cut.FindAll(".mac .mac-n").Select(e => e.TextContent).ToArray();
        public bool SendDisabled => Cut.FindComponent<MailComposeFooter>().Instance.Uploading;
        public string[] Messages => Toasts.Active.Select(t => t.Message).ToArray();
        public void Dispose() => Ctx.Dispose();
    }

    private static MailAttachment File(string name) => new(Guid.NewGuid(), name, 100, "application/pdf", null);

    [Fact]
    public void A_file_that_arrives_in_its_own_message_is_attached()
    {
        using var p = new Page();
        p.Finish(p.Pick("a.pdf"), File("a.pdf"));
        p.Cut.WaitForAssertion(() => Assert.Equal(["a.pdf"], p.Chips));
        Assert.Empty(p.Messages);
        Assert.Equal(0, p.Cancelled);
    }

    [Fact]
    public void Opening_another_message_ends_the_upload_and_the_new_one_is_free_to_send_and_attach()
    {
        using var p = new Page();
        p.Pick("old.pdf");
        Assert.True(p.SendDisabled);

        p.Open("Second");

        p.Cut.WaitForAssertion(() => Assert.False(p.SendDisabled));
        Assert.Empty(p.Chips);
        Assert.Equal(1, p.Cancelled);
        Assert.Contains("old.pdf", Assert.Single(p.Messages));

        p.Pick("new.pdf"); // not refused with "wait for the current upload"
        Assert.Equal(2, p.Started);
    }

    [Fact]
    public void A_late_result_or_progress_of_the_old_message_changes_nothing_in_the_new_one()
    {
        using var p = new Page();
        var old = p.Pick("old.pdf");
        p.Open("Second");
        var mine = p.Pick("new.pdf");

        p.Cut.InvokeAsync(() => { old.FileProgress(0, 50); old.FileDone(0, File("old.pdf"), null); });
        Assert.Equal(["new.pdf"], p.Chips);
        Assert.Contains("Uploading 0%", p.Cut.Markup);

        p.Finish(mine, File("new.pdf")); // completes both calls: the old message's must be dropped
        p.Cut.WaitForAssertion(() => Assert.Equal(["new.pdf"], p.Chips));
        Assert.Empty(p.Cut.FindAll(".mac.up"));
        Assert.Single(p.Messages);
    }

    [Fact]
    public void Closing_saves_the_files_that_had_arrived_and_names_the_one_that_had_not()
    {
        using var p = new Page();
        var done = File("done.pdf");
        var bridge = p.Pick("done.pdf", "half.pdf");
        p.Cut.InvokeAsync(() => bridge.FileDone(0, done, null));

        p.Cut.InvokeAsync(p.Cut.Instance.Close);

        p.Cut.WaitForAssertion(() => Assert.NotEmpty(p.Api.Drafts));
        Assert.Contains(done.Id.ToString(), p.Api.Drafts[^1].Body);
        Assert.Contains("half.pdf", Assert.Single(p.Messages));
        Assert.DoesNotContain("done.pdf", p.Messages[0]);
        Assert.Equal(1, p.Cancelled);
    }

    [Fact]
    public async Task Discarding_ends_the_upload_and_a_late_file_does_not_bring_the_draft_back()
    {
        using var p = new Page();
        var bridge = p.Pick("a.pdf");
        await p.Cut.InvokeAsync(() => p.Cut.FindComponent<MailComposeFooter>().Instance.OnDiscard.InvokeAsync());
        p.Finish(bridge, File("a.pdf"));
        await Task.Delay(2300); // past the 2 s autosave

        Assert.DoesNotContain(p.Api.Drafts, c => c.Method is "POST" or "PUT");
        Assert.Equal(1, p.Cancelled);
        Assert.Empty(p.Messages);
    }

    [Fact]
    public void Leaving_the_app_ends_the_upload()
    {
        using var p = new Page();
        p.Pick("a.pdf");
        p.Cut.InvokeAsync(p.Cut.Instance.Dispose);
        Assert.Equal(1, p.Cancelled);
    }

    // ── from the NAS ──

    private static void StartNas(Page p)
    {
        p.Api.NasGate = new TaskCompletionSource();
        p.Cut.FindAll(".mc-dz-link").Single(b => b.TextContent.Trim() == "iPop Files").Click();
        p.Cut.WaitForAssertion(() => p.Cut.Find(".syno-file-item").Click());
        p.Cut.WaitForAssertion(() => p.Cut.FindAll(".syno-file-item").Single(e => e.TextContent.Contains("nas.txt")).Click());
        p.Cut.FindAll("button").Single(b => b.TextContent.Trim() == "Attach Selected").Click();
        p.Cut.WaitForAssertion(() => Assert.Contains(p.Api.Calls, c => c.Path.EndsWith("from-nas")));
    }

    [Fact]
    public void Send_waits_for_a_file_still_coming_from_the_NAS_even_with_the_picker_closed()
    {
        using var p = new Page();
        StartNas(p);
        p.Cut.FindAll(".syno-picker-foot button").Single(b => b.TextContent.Trim() == "Cancel").Click();
        p.Cut.WaitForAssertion(() => Assert.True(p.SendDisabled));

        p.Cut.InvokeAsync(p.Api.NasGate!.SetResult);
        p.Cut.WaitForAssertion(() => Assert.Equal(["nas.txt"], p.Chips));
        p.Cut.WaitForAssertion(() => Assert.False(p.SendDisabled));
    }

    [Fact]
    public async Task A_NAS_file_of_a_closed_message_is_reported_and_the_picker_does_not_come_back()
    {
        using var p = new Page();
        StartNas(p);
        p.Cut.InvokeAsync(p.Cut.Instance.Close);
        p.Open("Second");

        Assert.Empty(p.Cut.FindAll(".syno-picker-dialog"));
        Assert.False(p.SendDisabled);
        await p.Cut.InvokeAsync(p.Api.NasGate!.SetResult);
        for (var i = 0; i < 100 && p.Messages.Length == 0; i++) await Task.Delay(50); // nothing renders to wait on
        Assert.Contains("not attached", Assert.Single(p.Messages));
        Assert.Empty(p.Chips);
    }
}
