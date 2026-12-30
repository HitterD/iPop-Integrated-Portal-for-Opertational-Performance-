using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using IPop.Web.Components.Calls;
using IPop.Web.Components.Meetings;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The meeting chat with pictures: runs, tray, sending / failing / trying again, deleting, "New messages", the new-message card,
/// and the chat in a meeting's details. Paste, drag and drop and the upload itself are tested in a browser.
[Collection("AvatarPhotos")]
public class MeetingChatUiTests
{
    private const string Me = "11111111-1111-4111-8111-111111111111", Budi = "22222222-2222-4222-8222-222222222222";
    private static string Id(int n) => $"aaaaaaaa-0000-4000-8000-{n:000000000000}";
    private static object Img(int n) => new { id = Id(n), name = $"{n}.png", size = 10, mime = "image/png", width = 1280, height = 800 };
    private static string Line(int n, string user, string text, int minute = 0, bool note = false, params object[] images) => JsonSerializer.Serialize(new
        { id = Id(n), userId = user, name = user == Me ? "Andi Pratama" : "Budi Santoso", text, sentAt = $"2026-12-30T03:{minute:00}:00Z", kind = "text", textIsNote = note, images = images.Length > 0 ? images : null });

    private sealed class Api : HttpMessageHandler
    {
        public Dictionary<string, (HttpStatusCode, string)> Answers { get; } = [];
        public List<string> Calls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var key = $"{r.Method} {r.RequestUri!.AbsolutePath}";
            Calls.Add(key);
            var (code, body) = Answers.GetValueOrDefault(key, (HttpStatusCode.NotFound, "{}"));
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private readonly Api api = new();
    private readonly ConfirmService confirm = new();

    private BunitContext Context(out MeetingRoomState state, bool phone = false)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api, disposeHandler: false) { BaseAddress = new Uri("http://localhost/") };
        var js = ctx.JSInterop.JSRuntime;
        var auth = new AuthState(http, js);
        var calls = new CallState(auth, http, js);
        var toasts = new ToastService();
        var files = new ChatAttachments(auth, http, js);
        state = new MeetingRoomState(auth, js, calls, toasts, files);
        var phoneState = new PhoneState(js);
        if (phone) phoneState.OnPhoneChanged(true);
        ctx.Services.AddSingleton(phoneState).AddSingleton(auth).AddSingleton(calls).AddSingleton(state).AddSingleton(http).AddSingleton(toasts).AddSingleton(files)
            .AddSingleton(confirm).AddSingleton(new MediaStream(auth, http)).AddScoped<PhotoViewerState>().AddScoped<OverlayStack>();
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, Me));
        return ctx;
    }

    private static MeetingRoomState.ChatPick Pick(string id) => new(id, id + ".png", "blob:" + id, 1280, 800, "image/png", 10);

    [Fact]
    public void Messages_in_a_row_show_the_name_once_and_ten_minutes_start_again()
    {
        using var ctx = Context(out var state);
        foreach (var l in new[] { Line(1, Budi, "a", 0), Line(2, Budi, "b", 5), Line(3, Budi, "c", 15), Line(4, Me, "d", 16) }) state.OnRoomChat(l);
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("button.mr-chat-btn").Click();
        Assert.Equal([false, true, false, false], cut.FindAll(".mr-m").Select(m => m.ClassList.Contains("run")));
        Assert.Equal(3, cut.FindAll(".mr-nm").Count);
    }

    [Fact]
    public void New_messages_line_and_card_appear_only_for_what_came_while_closed()
    {
        using var ctx = Context(out var state);
        state.OnRoomChat(Line(1, Me, "mine"));
        var cut = ctx.Render<MeetingRoomOverlay>();
        Assert.Empty(cut.FindAll(".mc-peek"));
        cut.InvokeAsync(() => { state.OnRoomChat(Line(2, Budi, "one", 1)); state.OnRoomChat(Line(3, Budi, "Sent a picture.", 2, true, Img(90))); });
        cut.WaitForAssertion(() => Assert.Contains("Image", cut.Find(".mc-peek").TextContent));
        Assert.DoesNotContain("Reload", cut.Markup);

        cut.Find(".mc-peek").Click();
        Assert.Empty(cut.FindAll(".mc-peek"));
        Assert.Equal("mr-m", cut.Find(".mc-new").NextElementSibling!.ClassList[0]);
        Assert.Contains("one", cut.Find(".mc-new").NextElementSibling!.TextContent);
        cut.Find("button.mr-chat-btn").Click(); cut.Find("button.mr-chat-btn").Click();   // closed and opened: all read
        Assert.Empty(cut.FindAll(".mc-new"));
    }

    [Fact]
    public async Task Pictures_wait_in_the_tray_are_sent_with_the_text_and_a_failure_can_be_tried_again()
    {
        using var ctx = Context(out var state);
        var answers = new Queue<MeetingRoomState.ChatUploadAnswer>([new() { Status = 0 }, new() { Status = 422, Body = """{"message":"'a.png' cannot be opened as a picture."}""" }]);
        var send = ctx.JSInterop.Setup<MeetingRoomState.ChatUploadAnswer?>("ipopMeetingChat.send", _ => true);
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("button.mr-chat-btn").Click();
        var panel = cut.FindComponent<MeetingChatPanel>();
        await cut.InvokeAsync(() => panel.Instance.OnChatPicked([Pick("a"), Pick("b")], [new("c.svg", "can’t be sent. Use JPG, PNG, WebP or GIF.")]));
        Assert.Equal(2, cut.FindAll(".mc-th").Count);
        Assert.Contains("c.svg", cut.Find(".mc-err").TextContent);

        await cut.InvokeAsync(() => panel.Instance.OnChatEnter("look"));
        Assert.Empty(cut.FindAll(".mc-th, .mc-err"));
        Assert.Contains("Sending 2 images", cut.Find(".mc-st").TextContent);
        var id = state.ChatOutbox.Single().Id;
        await cut.InvokeAsync(() => state.OnChatProgress(id, 62));
        Assert.Equal("62", cut.Find(".mc-prog").GetAttribute("aria-valuenow"));

        send.SetResult(answers.Dequeue());
        cut.WaitForAssertion(() => Assert.Equal("Not sent", cut.Find(".mc-st.bad .why").TextContent.Trim()));
        Assert.Contains("look", cut.Find(".mc-media.bad").TextContent);
        send = ctx.JSInterop.Setup<MeetingRoomState.ChatUploadAnswer?>("ipopMeetingChat.send", _ => true);
        send.SetResult(answers.Dequeue());
        cut.FindAll(".mc-st button")[1].Click();
        cut.WaitForAssertion(() => Assert.Contains("cannot be opened", cut.Find(".mc-st.bad .why").TextContent));
        Assert.Equal(id, state.ChatOutbox.Single().Id);   // the same id: never doubled

        // The room relay of that id wins from a lost answer.
        var relayed = Line(1, Me, "look", 0, false, Img(91), Img(92)).Replace(Id(1), id.ToString());
        await cut.InvokeAsync(() => state.OnRoomChat(relayed));
        Assert.Empty(state.ChatOutbox);
        Assert.Equal(2, cut.FindAll(".mr-m .media-tile img").Count);
    }

    [Fact]
    public async Task A_picture_the_server_left_out_is_named_and_the_rest_counts_as_sent()
    {
        using var ctx = Context(out var state);
        var send = ctx.JSInterop.Setup<MeetingRoomState.ChatUploadAnswer?>("ipopMeetingChat.send", _ => true);
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("button.mr-chat-btn").Click();
        var panel = cut.FindComponent<MeetingChatPanel>();
        await cut.InvokeAsync(() => panel.Instance.OnChatPicked([Pick("cut")], []));
        await cut.InvokeAsync(() => panel.Instance.OnChatEnter("just this"));

        // No picture could be opened: the answer is the text alone.
        var id = state.ChatOutbox.Single().Id;
        send.SetResult(new() { Status = 200, Body = JsonSerializer.Serialize(new { id, userId = Me, name = "Andi Pratama", text = "just this",
            sentAt = "2026-12-30T03:00:00Z", kind = "text", refused = new[] { "cut.png" } }) });
        cut.WaitForAssertion(() => Assert.Contains("can’t be opened as a picture.", cut.Find(".mc-err").TextContent));
        Assert.Contains("cut.png", cut.Find(".mc-err").TextContent);
        Assert.Empty(state.ChatOutbox);
        Assert.Contains("just this", Assert.Single(cut.FindAll(".mr-m")).TextContent);
    }

    [Fact]
    public async Task Sender_sees_delete_on_their_own_and_the_organizer_on_all_and_everyone_sees_it_gone()
    {
        using var ctx = Context(out var state);
        state.OnRoomChat(Line(1, Me, "mine")); state.OnRoomChat(Line(2, Budi, "Sent a picture.", 1, true, Img(90)));
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("button.mr-chat-btn").Click();
        Assert.Single(cut.FindAll(".mc-x"));
        await cut.InvokeAsync(() => state.OnRoomMetadata(JsonSerializer.Serialize(new { booking = new { meetingId = Id(500), organizerId = Me, endAt = "2099-01-01T00:00:00Z" } })));
        Assert.Equal(2, cut.FindAll(".mc-x").Count);

        cut.FindAll(".mc-x")[1].Click();
        Assert.Equal("Delete Budi’s message?", confirm.Current!.Title);
        confirm.Resolve(false);
        Assert.DoesNotContain(api.Calls, c => c.StartsWith("DELETE"));
        api.Answers[$"DELETE /api/meeting-rooms/chat/messages/{Id(2)}"] = (HttpStatusCode.NoContent, "");
        cut.FindAll(".mc-x")[1].Click();
        await cut.InvokeAsync(() => confirm.Resolve(true));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".mc-gone")));
        Assert.Empty(cut.FindAll(".media-tile"));

        await cut.InvokeAsync(() => state.OnRoomChatDeleted(Id(1)));   // by someone else
        Assert.Equal(2, cut.FindAll(".mc-gone").Count);
        Assert.Empty(cut.FindAll(".mc-x"));
    }

    [Fact]
    public async Task On_a_phone_a_long_press_opens_the_menu_instead_of_a_button()
    {
        using var ctx = Context(out var state, phone: true);
        state.OnRoomChat(Line(1, Me, "mine")); state.OnRoomChat(Line(2, Budi, "his", 1));
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("button.mr-chat-btn").Click();
        Assert.Empty(cut.FindAll(".mc-x"));
        Assert.Equal([Id(1), null], cut.FindAll(".mr-m").Select(m => m.GetAttribute("data-mc-hold")));
        await cut.InvokeAsync(() => cut.FindComponent<MeetingChatLines>().Instance.OnHold(Id(1)));
        Assert.Equal(["Copy text", "Delete message"], cut.FindAll(".mc-menu button").Select(b => b.TextContent.Trim()));
    }

    [Fact]
    public async Task What_was_missed_while_reconnecting_is_loaded_deletions_included()
    {
        using var ctx = Context(out var state);
        state.OnRoomChat(Line(1, Budi, "old"));
        state.SetChatOpen(true); state.SetChatOpen(false);
        api.Answers["GET /api/meeting-rooms/arabika/chat"] = (HttpStatusCode.OK,
            "[" + Line(1, Budi, "Message deleted").Replace("\"textIsNote\":false", "\"textIsNote\":true,\"deleted\":true") + "," + Line(2, Budi, "new", 1) + "]");
        state.OnRoomState("reconnecting"); state.OnRoomState("connected");
        for (var i = 0; i < 100 && state.Chat.Count < 2; i++) await Task.Delay(20);
        Assert.Equal((true, 1), (state.Chat[0].Deleted, state.Unread));
    }

    [Fact]
    public void Details_show_the_chat_row_open_it_and_come_back()
    {
        using var ctx = Context(out _);
        var meeting = Guid.Parse(Id(500));
        api.Answers[$"GET /api/meeting-rooms/meetings/{meeting}/chat/summary"] = (HttpStatusCode.OK, """{"messages":6,"images":5,"keptUntil":"2027-01-28T05:00:00Z"}""");
        api.Answers[$"GET /api/meeting-rooms/meetings/{meeting}/chat"] = (HttpStatusCode.OK,
            $$"""{"messages":[{{Line(1, Budi, "hi")}}],"keptUntil":"2027-01-28T05:00:00Z","canDeleteAll":false}""");
        var cut = ctx.Render<MeetingChatRow>(p => p.Add(c => c.MeetingId, meeting));
        cut.WaitForAssertion(() => Assert.Contains("6 messages, 5 images · kept until 28 January", cut.Markup));
        Assert.Empty(ctx.Render<MeetingChatRow>(p => p.Add(c => c.MeetingId, Guid.NewGuid())).FindAll(".ir"));   // refused: no row

        var back = false;
        var history = ctx.Render<MeetingChatHistory>(p => p.Add(c => c.MeetingId, meeting).Add(c => c.Title, "Weekly").Add(c => c.OnBack, () => back = true));
        history.WaitForAssertion(() => Assert.Contains("hi", history.Find(".mr-m").TextContent));
        Assert.Contains("Kept until 28 January 2027", history.Find(".mc-hist-foot").TextContent);
        Assert.Empty(history.FindAll(".mc-x, .mr-composer"));
        history.Find(".mc-hist-top button").Click();
        Assert.True(back);
    }
}
