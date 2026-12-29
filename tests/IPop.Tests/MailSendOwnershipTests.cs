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

/// A send belongs to the message it was started for (item 944). The composer is one instance for the whole session and the
/// server can be slow: whatever is open by the time the answer comes must be left alone, its draft too, and a message that
/// could not be sent must come back as a draft. Every case on desktop and phone.
public sealed partial class MailSendOwnershipTests
{
    private sealed record Call(string Method, string Path, JsonElement Body);

    /// <summary>The mail API, with a send (and a draft save) that waits until the test lets it go.</summary>
    private sealed class Api : HttpMessageHandler
    {
        private readonly List<Call> calls = [];
        public Queue<TaskCompletionSource<bool>> Sends { get; } = [];
        public TaskCompletionSource? DraftGate { get; set; }
        public bool DraftsFail { get; set; }
        public Guid? DeletedDraft { get; set; }
        public bool Offline { get; set; }
        public Guid NewDraftId { get; } = Guid.NewGuid();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (Offline) throw new HttpRequestException("no connection");
            var path = req.RequestUri!.AbsolutePath;
            var text = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
            lock (calls) calls.Add(new(req.Method.Method, path, text == "" ? default : JsonDocument.Parse(text).RootElement.Clone()));
            if (path == "/api/mail/send" || path.EndsWith("/forward"))
            {
                TaskCompletionSource<bool>? gate;
                lock (Sends) Sends.TryDequeue(out gate);
                return gate is null || await gate.Task ? Ok(new { success = true, mailId = Guid.NewGuid() }) : new(HttpStatusCode.InternalServerError);
            }
            if (path == "/api/mail/recipients/preview")
                return Ok(new { total = 60, individuals = 60, duplicates = 0, limit = 1000, needsConfirm = true, groups = Array.Empty<object>(), skipped = Array.Empty<object>(), invalid = Array.Empty<string>() });
            if (path.StartsWith("/api/mail/drafts"))
            {
                if (DraftGate is { } g && req.Method != HttpMethod.Delete) await g.Task;
                if (DraftsFail && req.Method != HttpMethod.Delete) return new(HttpStatusCode.InternalServerError);
                if (DeletedDraft is { } d && path.EndsWith(d.ToString()))
                    return new(HttpStatusCode.NotFound) { Content = JsonContent.Create(new { code = "draft_not_found", message = "draft_not_found" }) };
                return Ok(new { success = true, mailId = path.Length > "/api/mail/drafts/".Length ? Guid.Parse(path[^36..]) : NewDraftId });
            }
            if (path == "/api/meetings") return Ok(new { });
            return new(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Ok(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
        public Call[] All { get { lock (calls) return calls.ToArray(); } }
        public Call[] Sent => All.Where(c => c.Path == "/api/mail/send").ToArray();
        public Call[] Saves => All.Where(c => c.Path.StartsWith("/api/mail/drafts") && c.Method != "DELETE").ToArray();
        public Guid[] Deleted => All.Where(c => c.Path.StartsWith("/api/mail/drafts") && c.Method == "DELETE").Select(c => Guid.Parse(c.Path[^36..])).ToArray();
    }

    private sealed class Page : IDisposable
    {
        public BunitContext Ctx { get; } = new();
        public Api Api { get; } = new();
        public ToastService Toasts { get; } = new(_ => TimeSpan.FromMinutes(5));
        public JSRuntimeInvocationHandler<string> Editor { get; }
        public IRenderedComponent<MailComposer> Cut { get; }
        public int SentEvents { get; private set; }
        public bool? Open { get; private set; }

        public Page(bool phone, string? editorHtml = "<p>typed</p>")
        {
            Ctx.JSInterop.Mode = JSRuntimeMode.Loose;
            Editor = Ctx.JSInterop.Setup<string>("ipop.rte.getHtml", _ => true);
            if (editorHtml is not null) Editor.SetResult(editorHtml);
            var http = new HttpClient(Api) { BaseAddress = new Uri("http://localhost/") };
            var auth = new AuthState(http, Ctx.JSInterop.JSRuntime);
            var device = new PhoneState(Ctx.JSInterop.JSRuntime);
            device.OnPhoneChanged(phone);
            Ctx.Services.AddSingleton(auth);
            Ctx.Services.AddSingleton(http);
            Ctx.Services.AddSingleton(new MailService(auth, http));
            Ctx.Services.AddSingleton(Toasts);
            Ctx.Services.AddSingleton<MailTagService>();
            Ctx.Services.AddSingleton<IPop.Web.Services.MediaStream>();
            Ctx.Services.AddSingleton(device);
            Ctx.Services.AddSingleton(new ConfirmService());
            Ctx.Services.AddScoped<OverlayStack>();
            Ctx.Services.AddScoped<PhotoViewerState>();
            Cut = Ctx.Render<MailComposer>(ps => ps
                .Add(c => c.OnSent, () => SentEvents++)
                .Add(c => c.IsOpenChanged, open => Open = open));
        }

        /// <summary>Polls: most of what is checked here (requests, toasts) renders nothing to wait on.</summary>
        public void Eventually(Action check)
        {
            for (var until = DateTime.UtcNow.AddSeconds(15); ; Thread.Sleep(20))
            {
                try { Cut.InvokeAsync(check).GetAwaiter().GetResult(); return; }
                catch (Exception) when (DateTime.UtcNow < until) { }
            }
        }
        public void Do(Action<MailComposer> act) => Cut.InvokeAsync(() => act(Cut.Instance)).GetAwaiter().GetResult();
        public void OpenNew(string subject, int people = 1) => Do(c => c.OpenNew(initialSubject: subject, initialBody: $"<p>{subject}</p>",
            initialTo: Enumerable.Range(1, people).Select(_ => Person(subject)).ToList()));
        public void OpenDraft(MailDetail d) => Do(c => c.OpenDraft(d));

        /// <summary>Presses Send; the server answers when the returned gate is set (true = sent).</summary>
        public TaskCompletionSource<bool> Send()
        {
            var gate = Gate();
            var before = Api.Sent.Length;
            Press();
            Eventually(() => Assert.Equal(before + 1, Api.Sent.Length));
            return gate;
        }
        public TaskCompletionSource<bool> Gate()
        {
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (Api.Sends) Api.Sends.Enqueue(gate);
            return gate;
        }
        public void Press() => Cut.Find(".composer-foot .send-main").Click();
        public bool Sending => Cut.FindComponent<MailComposeFooter>().Instance.Sending;
        public string Title => Cut.Find(".composer-head .title-text").TextContent;
        public string Body => Cut.FindComponent<MailRteEditor>().Instance.Value ?? "";
        public string[] Messages => Toasts.Active.Select(t => t.Message).ToArray();
        public void Dispose() => Ctx.Dispose();
    }

    private static MemberSearchRow Person(string name) { var id = Guid.NewGuid(); return new(id.ToString(), $"To {name}", null, "ICT", id, "x@y", "SPJ"); }

    private static MailDetail Draft(string subject) => new(Guid.NewGuid(), Guid.NewGuid(), "Me", "", subject, $"<p>{subject} body</p>", true, null,
        null, null, null, 1, false, true, "draft", null, null, [new(Guid.NewGuid(), $"To {subject}", "", "x@y", "to")], [], []);

    private static string Subject(Call c) => c.Body.GetProperty("subject").GetString()!;
    private static string Html(Call c) => c.Body.GetProperty("body").GetString()!;

    /// <summary>For things that must NOT happen: gives them the time to go wrong.</summary>
    private static Task Settle() => Task.Delay(300);

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_sent_message_leaves_the_draft_opened_meanwhile_open_and_intact(bool phone)
    {
        using var p = new Page(phone);
        var first = Draft("First");
        var second = Draft("Second");
        p.OpenDraft(first);
        var gate = p.Send();
        p.OpenDraft(second);

        gate.SetResult(true);
        p.Eventually(() => Assert.Equal(1, p.SentEvents));
        await Settle();

        Assert.True(p.Open);
        Assert.Equal("Second", p.Title);
        Assert.Contains("Second body", p.Body);
        Assert.Equal([first.Id], p.Api.Deleted);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Typing_in_the_next_message_is_still_saved_after_the_first_one_went_out(bool phone)
    {
        using var p = new Page(phone);
        p.OpenNew("First");
        var gate = p.Send();
        p.OpenNew("Second");
        p.Do(c => c.MarkDirty());

        gate.SetResult(true);
        p.Eventually(() => Assert.Equal(1, p.SentEvents));
        await Settle();
        Assert.True(p.Open);

        p.Do(c => c.Close());
        p.Eventually(() => Assert.Contains(p.Api.Saves, s => Subject(s) == "Second"));
        Assert.DoesNotContain(p.Api.Saves, s => Subject(s) == "First");
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_failed_send_goes_back_to_its_own_draft_and_leaves_the_open_one_alone(bool phone)
    {
        using var p = new Page(phone);
        var first = Draft("First");
        var second = Draft("Second");
        p.OpenDraft(first);
        var gate = p.Send();
        p.OpenDraft(second);

        gate.SetResult(false);
        p.Eventually(() => Assert.Contains(p.Messages, m => m.Contains("First") && m.Contains("Drafts")));
        await Settle();

        var save = Assert.Single(p.Api.Saves);
        Assert.Equal(("PUT", $"/api/mail/drafts/{first.Id}", "First"), (save.Method, save.Path, Subject(save)));
        Assert.Equal("<p>typed</p>", Html(save));
        Assert.True(p.Open);
        Assert.Equal("Second", p.Title);
        Assert.Contains("Second body", p.Body);
        Assert.Empty(p.Api.Deleted);
    }

    [Theory, InlineData(false), InlineData(true)]
    public void A_new_message_that_fails_after_the_window_was_closed_becomes_a_draft(bool phone)
    {
        using var p = new Page(phone);
        p.OpenNew("First");
        var gate = p.Send();
        p.Do(c => c.Close());

        gate.SetResult(false);
        p.Eventually(() => Assert.Contains(p.Messages, m => m.Contains("First") && m.Contains("Drafts")));
        Assert.Equal(("POST", "First"), (p.Api.Saves.Single().Method, Subject(p.Api.Saves.Single())));
        Assert.False(p.Open);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Closing_the_second_message_first_keeps_both_right(bool phone)
    {
        using var p = new Page(phone);
        var second = Draft("Second");
        p.OpenNew("First");
        var gate = p.Send();
        p.OpenDraft(second);
        p.Do(c => { c.MarkDirty(); c.Close(); });
        p.Eventually(() => Assert.Single(p.Api.Saves));

        gate.SetResult(true);
        p.Eventually(() => Assert.Equal(1, p.SentEvents));
        await Settle();
        Assert.Equal(("PUT", $"/api/mail/drafts/{second.Id}"), (p.Api.Saves.Single().Method, p.Api.Saves.Single().Path));
        Assert.Empty(p.Api.Deleted);
        Assert.False(p.Open);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Discarding_the_second_message_while_the_first_is_going_out_removes_only_the_second(bool phone)
    {
        using var p = new Page(phone);
        var first = Draft("First");
        var second = Draft("Second");
        p.OpenDraft(first);
        var gate = p.Send();
        p.OpenDraft(second);
        await p.Cut.InvokeAsync(() => p.Cut.FindComponent<MailComposeFooter>().Instance.OnDiscard.InvokeAsync());
        Assert.Equal([second.Id], p.Api.Deleted);

        gate.SetResult(false);
        p.Eventually(() => Assert.Equal(first.Id.ToString(), p.Api.Saves.Single().Path[^36..]));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task What_goes_out_is_the_message_Send_was_pressed_in_even_if_its_save_was_still_running(bool phone)
    {
        using var p = new Page(phone);
        p.Api.DraftGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        p.OpenNew("First");
        p.Do(c => c.MarkDirty());
        p.Eventually(() => Assert.Single(p.Api.Saves)); // the autosave, not answered yet
        p.Press();
        var second = Draft("Second");
        p.OpenDraft(second);

        p.Api.DraftGate.SetResult();
        p.Eventually(() => Assert.Equal(1, p.SentEvents));
        await Settle();
        var sent = Assert.Single(p.Api.Sent);
        Assert.Equal(("First", "<p>typed</p>"), (Subject(sent), Html(sent)));
        Assert.Equal([p.Api.NewDraftId], p.Api.Deleted);
        Assert.True(p.Open);
        Assert.Equal("Second", p.Title);
    }

    [Theory, InlineData(false), InlineData(true)]
    public void The_last_words_read_from_the_editor_never_land_in_the_next_message(bool phone)
    {
        using var p = new Page(phone, editorHtml: null);
        p.OpenNew("First");
        p.Press(); // the editor has not answered yet
        p.OpenDraft(Draft("Second"));

        p.Cut.InvokeAsync(() => p.Editor.SetResult("<p>First, last words</p>"));
        p.Eventually(() => Assert.Equal(1, p.SentEvents));
        Assert.Equal(("First", "<p>First, last words</p>"), (Subject(p.Api.Sent.Single()), Html(p.Api.Sent.Single())));
        Assert.Contains("Second body", p.Body);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Two_sends_at_once_do_not_free_each_others_button(bool phone)
    {
        using var p = new Page(phone);
        p.OpenNew("First");
        var one = p.Send();
        p.OpenNew("Second");
        var two = p.Send();

        one.SetResult(true);
        p.Eventually(() => Assert.Equal(1, p.SentEvents));
        await Settle();
        Assert.True(p.Sending); // else a second press sends "Second" twice
        Assert.True(p.Open);

        two.SetResult(true);
        p.Eventually(() => Assert.Equal(2, p.SentEvents));
        Assert.Equal(["First", "Second"], p.Api.Sent.Select(Subject));
        p.Eventually(() => Assert.False(p.Open));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Schedule_send_is_bound_to_its_message_too(bool phone)
    {
        using var p = new Page(phone);
        var first = Draft("First");
        p.OpenDraft(first);
        var gate = p.Gate();
        _ = p.Cut.InvokeAsync(() => p.Cut.FindComponent<MailComposeFooter>().Instance.OnPreset.InvokeAsync(1));
        p.Eventually(() => Assert.Single(p.Api.Sent));
        p.OpenDraft(Draft("Second"));

        gate.SetResult(false);
        p.Eventually(() => Assert.Contains(p.Messages, m => m.Contains("First") && m.Contains("scheduled")));
        await Settle();
        Assert.NotEqual(JsonValueKind.Null, p.Api.Sent.Single().Body.GetProperty("scheduledAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, p.Api.Saves.Single().Body.GetProperty("scheduledAt").ValueKind); // a draft waits for nobody
        Assert.Equal("Second", p.Title);
        Assert.True(p.Open);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_big_mail_left_at_its_confirmation_is_not_sent_but_kept_as_a_draft(bool phone)
    {
        using var p = new Page(phone);
        p.OpenNew("First", people: 60);
        p.Press();
        p.Eventually(() => p.Cut.Find(".mc-cf-go"));
        p.OpenDraft(Draft("Second"));

        p.Eventually(() => Assert.Equal("First", Subject(p.Api.Saves.Single())));
        await Settle();
        Assert.Equal(60, p.Api.Saves.Single().Body.GetProperty("to").GetArrayLength());
        Assert.Empty(p.Api.Sent);
        Assert.Empty(p.Cut.FindAll(".mc-cf"));
        Assert.Equal("Second", p.Title);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_draft_that_is_being_sent_cannot_be_opened_a_second_time(bool phone)
    {
        using var p = new Page(phone);
        var first = Draft("First");
        p.OpenDraft(first);
        var gate = p.Send();
        p.Do(c => c.Close());
        p.OpenDraft(first);
        Assert.False(p.Open);
        Assert.Contains(p.Messages, m => m.Contains("being sent"));

        gate.SetResult(false); // it is a draft again, so it opens again
        p.Eventually(() => Assert.Single(p.Api.Saves));
        await Settle();
        p.OpenDraft(first);
        Assert.True(p.Open);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task When_the_draft_cannot_be_saved_either_the_message_can_be_tried_again(bool phone)
    {
        using var p = new Page(phone);
        p.OpenNew("First");
        var gate = p.Send();
        p.OpenNew("Second");
        p.Api.DraftsFail = true;
        gate.SetResult(false);
        p.Eventually(() => Assert.Contains(p.Toasts.Active, t => t.UndoLabel == "Try again"));

        p.Api.DraftsFail = false;
        await p.Cut.InvokeAsync(() => p.Toasts.RunUndoAsync(p.Toasts.Active.Single(t => t.UndoLabel == "Try again").Id));
        Assert.Contains(p.Messages, m => m.Contains("First") && m.Contains("Drafts"));
        Assert.Equal("First", Subject(p.Api.Saves[^1]));
        Assert.Equal("Second", p.Title);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_message_discarded_while_it_goes_out_does_not_come_back_as_a_draft(bool phone)
    {
        using var p = new Page(phone);
        p.OpenDraft(Draft("First"));
        var gate = p.Send();
        await p.Cut.InvokeAsync(() => p.Cut.FindComponent<MailComposeFooter>().Instance.OnDiscard.InvokeAsync());
        gate.SetResult(false);
        p.Eventually(() => Assert.Contains(p.Messages, m => m.Contains("First") && m.Contains("wasn't sent")));
        await Settle();
        Assert.Empty(p.Api.Saves);
        Assert.False(p.Open);
    }

    [Theory, InlineData(false), InlineData(true)]
    public void The_meeting_made_after_the_send_is_the_one_of_the_sent_message(bool phone)
    {
        using var p = new Page(phone);
        var start = new DateTime(2027, 1, 5, 9, 0, 0);
        var first = Draft("First") with
        {
            DraftExtra = JsonSerializer.Serialize(new { Meeting = true, Start = start, End = start.AddHours(1), Reminder = 10, Location = "Room 1", ForwardOf = (Guid?)null, ForwardAtts = (object?)null }),
        };
        p.OpenDraft(first);
        var gate = p.Send();
        p.OpenDraft(Draft("Second"));
        gate.SetResult(true);
        p.Eventually(() => Assert.Equal(1, p.SentEvents));

        var meeting = p.Api.All.Single(c => c.Path == "/api/meetings").Body;
        Assert.Equal(("First", "Room 1"), (meeting.GetProperty("title").GetString(), meeting.GetProperty("location").GetString()));
        Assert.Equal(first.Recipients[0].UserId, meeting.GetProperty("attendeeIds")[0].GetGuid());
    }

    [Theory, InlineData(false), InlineData(true)]
    public void A_failed_send_still_on_screen_stays_there_as_before(bool phone)
    {
        using var p = new Page(phone);
        p.OpenNew("First");
        var gate = p.Send();
        gate.SetResult(false);
        p.Eventually(() => Assert.False(p.Sending));
        Assert.True(p.Open);
        Assert.Equal("First", p.Title);
        Assert.Empty(p.Api.Saves);
        Assert.Single(p.Messages);
    }

    [Theory, InlineData(false), InlineData(true)]
    public void A_file_refused_while_sending_can_be_picked_again(bool phone)
    {
        using var p = new Page(phone);
        p.OpenNew("First");
        p.Send();
        var input = p.Cut.FindComponents<InputFile>().First(i => i.Markup.Contains("mc-file-input"));
        p.Cut.InvokeAsync(() => input.Instance.OnChange.InvokeAsync(new InputFileChangeEventArgs([])));
        p.Eventually(() => Assert.Contains(p.Ctx.JSInterop.Invocations, i => i.Identifier == "ipop.clearFileInput"));
    }
}
