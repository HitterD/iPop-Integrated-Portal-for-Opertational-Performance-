using System.Net;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Chat;
using IPop.Application.Search;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;
using static IPop.Tests.ChatNikPrivacyWorld;

namespace IPop.Tests;

/// Item 237 step B3: an ordinary user never receives anybody else's NIK from Chat. Every endpoint is the REAL one (ChatNikPrivacyWorld: real ChatService,
/// real filter, SQLite); each body is scanned for every NIK of every other person. An admin still gets them, and Chat:HideNik=false (the way back for an
/// older client) gives them to everybody again, which also proves the scan is not vacuous.
public class ChatNikPrivacyTests
{
    private static async Task<string> Body(HttpClient c, HttpRequestMessage req, HttpStatusCode? expect = HttpStatusCode.OK)
    {
        var res = await c.SendAsync(req);
        var body = await res.Content.ReadAsStringAsync();
        if (expect is { } e) Assert.True(e == res.StatusCode, $"{req.Method} {req.RequestUri} -> {(int)res.StatusCode}: {body}");
        return body;
    }

    private static string[] Leaked(string body) => Others.Where(n => body.Contains(n, StringComparison.OrdinalIgnoreCase)).ToArray();

    /// (path, the NIK-bearing field the viewer would have got before B3 (""= none)). Paths are built from the seeded ids.
    private static (string Path, bool HasNikFields)[] Reads(ChatNikPrivacyWorld w) =>
    [
        ("/api/chat/rooms?tab=direct", true),
        ("/api/chat/rooms?tab=groups", false),
        ("/api/chat/rooms/archived", false),
        ($"/api/chat/rooms/{w.Dm.Id}", true),
        ($"/api/chat/rooms/{w.Group.Id}", true),
        ($"/api/chat/rooms/{w.Group.Id}/messages", true),
        ($"/api/chat/rooms/{w.Group.Id}/messages?pageSize=3", true),
        ($"/api/chat/rooms/{w.Dm.Id}/messages", true),
        ($"/api/chat/messages/{w.Thread.Id}/thread", true),
        ($"/api/chat/rooms/{w.Group.Id}/media", true),
        ($"/api/chat/rooms/{w.Group.Id}/attachments", false),
        ($"/api/chat/rooms/{w.Group.Id}/pins", false),
        ("/api/chat/saved", false),
        ("/api/chat/mentions/unread", true),
        ($"/api/chat/rooms/{w.Group.Id}/read-counts?ids={w.Hello.Id}", false),
        ($"/api/chat/messages/{w.Hello.Id}/seen", false),
        ($"/api/chat/messages/{w.Hello.Id}/forward-origin", false),
        ($"/api/chat/rooms/{w.Group.Id}/audit", false),
        ($"/api/chat/rooms/{w.Group.Id}/mention-all/quota", false),
        ("/api/chat/blocked-users", false),
        ("/api/chat/users/directory", true),
        ("/api/chat/people?q=ri", true),
        ($"/api/chat/users/{w.Ra.Id}", true),
    ];

    private static readonly string[] Visible = ["RoomsDirect", "RoomDetail", "Messages", "Thread", "Media", "Mentions"];

    [Fact]
    public async Task An_ordinary_user_gets_no_NIK_of_anybody_else_from_any_read_endpoint()
    {
        using var w = new ChatNikPrivacyWorld();
        var (app, c) = await w.StartAsync();
        try
        {
            foreach (var (path, _) in Reads(w))
            {
                var body = await Body(c, Req(HttpMethod.Get, path, MeNik), null);
                Assert.True(Leaked(body).Length == 0, $"{path} leaked {string.Join(",", Leaked(body))}: {body[..Math.Min(400, body.Length)]}");
            }
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task The_scan_is_not_vacuous_the_same_endpoints_do_carry_NIKs_when_the_switch_is_off_and_for_an_admin()
    {
        using var off = new ChatNikPrivacyWorld(hideNik: false);
        var (app, c) = await off.StartAsync();
        var leaking = 0;
        try
        {
            foreach (var (path, has) in Reads(off).Where(r => r.HasNikFields))
            {
                var body = await Body(c, Req(HttpMethod.Get, path, MeNik), null);
                if (Leaked(body).Length > 0) leaking++;
            }
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
        Assert.True(leaking >= 6, $"with Chat:HideNik=false the NIK-bearing endpoints must carry NIKs (found {leaking})");

        using var w = new ChatNikPrivacyWorld();
        var (app2, c2) = await w.StartAsync();
        try
        {
            // The admin is a member of the group: room detail, messages, thread, mentions-less reads still carry the NIKs.
            foreach (var path in new[] { $"/api/chat/rooms/{w.Group.Id}", $"/api/chat/rooms/{w.Group.Id}/messages", $"/api/chat/messages/{w.Thread.Id}/thread", $"/api/chat/rooms/{w.Group.Id}/media" })
            {
                var body = await Body(c2, Req(HttpMethod.Get, path, AdmNik, admin: true), null);
                Assert.True(Leaked(body).Length > 0, $"admin {path} must still carry the NIKs");
            }
            // And an admin can still look somebody up by NIK (an older client sends it).
            var res = await c2.SendAsync(Req(HttpMethod.Get, $"/api/chat/users/{RaNik}", AdmNik, admin: true));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }
        finally { c2.Dispose(); await app2.StopAsync(); await app2.DisposeAsync(); }
    }

    [Fact]
    public async Task The_caller_keeps_their_own_NIK_and_the_NIK_fields_stay_present_but_empty()
    {
        using var w = new ChatNikPrivacyWorld();
        var (app, c) = await w.StartAsync();
        try
        {
            var send = await Body(c, Req(HttpMethod.Post, $"/api/chat/rooms/{w.Group.Id}/messages", MeNik, body: new { content = "my own words", idempotencyKey = Guid.NewGuid() }));
            using var doc = JsonDocument.Parse(send);
            var msg = doc.RootElement.GetProperty("message");
            Assert.Equal(MeNik, msg.GetProperty("senderNik").GetString());                // mine: allowed
            var list = JsonDocument.Parse(await Body(c, Req(HttpMethod.Get, $"/api/chat/rooms/{w.Group.Id}/messages", MeNik))).RootElement.GetProperty("items");
            foreach (var m in list.EnumerateArray())
            {
                Assert.True(m.TryGetProperty("senderNik", out var sn), "the property is still there (an older client reads it)");
                Assert.Equal(m.GetProperty("senderId").GetGuid() == w.Me.Id ? MeNik : "", sn.GetString());
                Assert.Equal(JsonValueKind.Array, m.GetProperty("mentionedNiks").ValueKind);
            }
            var mention = list.EnumerateArray().Single(m => m.GetProperty("id").GetGuid() == w.Mention.Id);
            Assert.Equal(new[] { MeNik }, mention.GetProperty("mentionedNiks").EnumerateArray().Select(x => x.GetString()).ToArray());   // of Maya and Rina: only mine
            Assert.Equal(new[] { w.Me.Id, w.Ra.Id }.Order().ToArray(), mention.GetProperty("mentionedUserIds").EnumerateArray().Select(x => x.GetGuid()).Order().ToArray());   // ids are for everybody
            var rooms = JsonDocument.Parse(await Body(c, Req(HttpMethod.Get, "/api/chat/rooms?tab=direct", MeNik))).RootElement.GetProperty("items");
            var dm = rooms.EnumerateArray().Single();
            Assert.Equal("", dm.GetProperty("recipientNik").GetString());
            Assert.Equal(w.Ra.Id, dm.GetProperty("recipientUserId").GetGuid());
            var members = JsonDocument.Parse(await Body(c, Req(HttpMethod.Get, $"/api/chat/rooms/{w.Group.Id}", MeNik))).RootElement;
            Assert.All(members.GetProperty("members").EnumerateArray(), m => Assert.Equal(m.GetProperty("userId").GetGuid() == w.Me.Id ? MeNik : "", m.GetProperty("nik").GetString()));
            Assert.All(members.GetProperty("mentionDirectory").EnumerateArray(), m => Assert.Equal(m.GetProperty("userId").GetGuid() == w.Me.Id ? MeNik : "", m.GetProperty("nik").GetString()));
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task Every_write_endpoint_answers_without_a_foreign_NIK()
    {
        using var w = new ChatNikPrivacyWorld();
        var (app, c) = await w.StartAsync();
        try
        {
            var sent = await Body(c, Req(HttpMethod.Post, $"/api/chat/rooms/{w.Group.Id}/messages", MeNik, body: new { content = $"hey @[Rina Real](u:{w.Ra.Id:D})", idempotencyKey = Guid.NewGuid() }));
            Assert.Empty(Leaked(sent));
            var id = JsonDocument.Parse(sent).RootElement.GetProperty("message").GetProperty("id").GetGuid();
            Assert.Empty(Leaked(await Body(c, Req(HttpMethod.Put, $"/api/chat/rooms/{w.Group.Id}/messages/{id}", MeNik, body: new { content = $"edited @[Rina Real](u:{w.Ra.Id:D})" }))));
            Assert.Empty(Leaked(await Body(c, Req(HttpMethod.Post, $"/api/chat/messages/{w.Thread.Id}/thread", MeNik, body: new { content = "reply", idempotencyKey = Guid.NewGuid() }))));
            Assert.Empty(Leaked(await Body(c, Req(HttpMethod.Post, $"/api/chat/rooms/{w.Group.Id}/messages/{w.Hello.Id}/forward", MeNik, body: new { targetRoomId = w.Dm.Id }))));
            Assert.Empty(Leaked(await Body(c, Req(HttpMethod.Post, $"/api/chat/messages/{w.Hello.Id}/reactions", MeNik, body: new { emoji = "👍" }))));
            Assert.Empty(Leaked(await Body(c, Req(HttpMethod.Post, $"/api/chat/rooms/{w.Group.Id}/pins/{w.Thread.Id}", MeNik))));
            Assert.Empty(Leaked(await Body(c, Req(HttpMethod.Post, $"/api/chat/saved/{w.Mention.Id}", MeNik))));
            Assert.Empty(Leaked(await Body(c, Req(HttpMethod.Post, $"/api/chat/messages/{w.LegacyPoll.Id}/poll/vote", MeNik, body: new { optionIndex = 1 }))));
            Assert.Empty(Leaked(await Body(c, Req(HttpMethod.Post, $"/api/chat/rooms/{w.Dm.Id}/read", MeNik), null)));
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    // ── Old polls: the voter list is NIKs in the stored text, however the message is shown ──

    [Fact]
    public async Task An_old_poll_shows_ids_not_NIKs_also_when_it_was_forwarded_as_raw_text_and_the_stored_rows_are_untouched()
    {
        using var w = new ChatNikPrivacyWorld();
        var (app, c) = await w.StartAsync();
        try
        {
            var page = JsonDocument.Parse(await Body(c, Req(HttpMethod.Get, $"/api/chat/rooms/{w.Group.Id}/messages", MeNik))).RootElement.GetProperty("items");
            var card = page.EnumerateArray().Single(m => m.GetProperty("id").GetGuid() == w.LegacyPoll.Id).GetProperty("content").GetString()!;
            var raw = page.EnumerateArray().Single(m => m.GetProperty("id").GetGuid() == w.ForwardedPoll.Id).GetProperty("content").GetString()!;
            foreach (var shown in new[] { card, raw })
            {
                Assert.Empty(Leaked(shown));
                Assert.DoesNotContain(MeNik, shown);                                       // even my own NIK is not echoed in a poll: ids only
                Assert.Contains(w.Ra.Id.ToString(), shown);
                Assert.Contains(w.Me.Id.ToString(), shown);
            }
            Assert.StartsWith("[poll]", card);
            Assert.StartsWith("[forwarded] [poll]", raw);                                  // still the same message, same shape
            Assert.Contains(RaNik, w.T.Verify().ChatMessages.Single(m => m.Id == w.LegacyPoll.Id).Content);     // never rewritten in the database
            // Previews and the room list say "Poll", never the JSON.
            Assert.Equal("📊 Poll", IPop.Application.Chat.Mentions.MentionPlainText.Project(w.ForwardedPoll.Content, 200));
            Assert.Equal("📊 Poll", ReplyQuote.Text("text", w.ForwardedPoll.Content, false));
            Assert.Equal("📊 Poll", RoomPreview.Build("dm", "text", w.ForwardedPoll.Content, false, "x", false));
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    // ── The NIK lookup is no oracle ──

    [Fact]
    public async Task A_NIK_as_the_key_of_a_person_lookup_is_refused_like_a_missing_user_but_an_id_and_the_own_NIK_work()
    {
        using var w = new ChatNikPrivacyWorld();
        var (app, c) = await w.StartAsync();
        try
        {
            var real = await c.SendAsync(Req(HttpMethod.Get, $"/api/chat/users/{RaNik}", MeNik));
            var none = await c.SendAsync(Req(HttpMethod.Get, "/api/chat/users/NOBODY-P-0", MeNik));
            Assert.Equal(HttpStatusCode.NotFound, real.StatusCode);
            Assert.Equal(await none.Content.ReadAsStringAsync(), await real.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Req(HttpMethod.Get, $"/api/chat/users/{w.Ra.Id}", MeNik))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Req(HttpMethod.Get, $"/api/chat/users/{MeNik}", MeNik))).StatusCode);
            // People search never matches a NIK for an ordinary user (it would be the same oracle).
            var people = await Body(c, Req(HttpMethod.Get, $"/api/chat/people?q={RaNik}", MeNik));
            Assert.DoesNotContain("Rina Real", people);
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    // ── The filter itself: search results (ILike, Npgsql only), a response nobody wrote a rule for, the rule list ──

    private static MessageDto Msg(Guid sender, string nik, params string[] mentioned) =>
        new(Guid.NewGuid(), Guid.NewGuid(), sender, "X", nik, "text", "hi", DateTime.UtcNow, null, false, null, null, null, null, 0, null, [], [], mentioned, false, Guid.NewGuid());

    [Fact]
    public void Search_results_and_the_other_response_types_are_blanked_by_the_same_rules()
    {
        var me = Guid.NewGuid(); var other = Guid.NewGuid();
        var page = (PagedResult<MessageDto>)ChatNikRedaction.Apply(new PagedResult<MessageDto>([Msg(me, "MINE", "MINE", "THEIRS"), Msg(other, "THEIRS", "THEIRS")], 2, 1, 20), me, "MINE")!;
        Assert.Equal(["MINE", ""], page.Items.Select(m => m.SenderNik));
        Assert.Equal(new[] { "MINE" }, page.Items[0].MentionedNiks);
        Assert.Empty(page.Items[1].MentionedNiks);
        var rooms = (PagedResult<RoomListDto>)ChatNikRedaction.Apply(new PagedResult<RoomListDto>([new RoomListDto(Guid.NewGuid(), "dm", null, "THEIRS", "N", null, null, 0, false, false, false, null, false, false, null, RecipientUserId: other)], 1, 1, 20), me, "MINE")!;
        Assert.Equal("", rooms.Items.Single().RecipientNik);
        Assert.Equal(other, rooms.Items.Single().RecipientUserId);
        Assert.Equal("", ((TypingDto)ChatNikRedaction.Apply(new TypingDto(Guid.NewGuid(), "THEIRS", "N", true, other), me, "MINE")!).UserNik);
        Assert.Equal("", ChatNikRedaction.ForBroadcast(Msg(me, "MINE", "MINE")).SenderNik);                  // a room-wide event has no "caller"
        Assert.Empty(ChatNikRedaction.ForBroadcast(Msg(me, "MINE", "MINE")).MentionedNiks);
        var found = (List<ChatUserEndpoints.SearchHit>)ChatNikRedaction.Apply(new List<ChatUserEndpoints.SearchHit> { new(other, "THEIRS", "N", null, null, "#000"), new(other, null, "M", null, null, "#000") }, me, "MINE")!;
        Assert.Equal(["", null], found.Select(h => h.Nik));                                                  // null stays null
    }

    private sealed record Unruled(string Name, string SomebodyNik);

    [Fact]
    public async Task A_response_that_reaches_a_NIK_field_without_a_rule_is_refused_not_sent()
    {
        using var w = new ChatNikPrivacyWorld();
        var (app, c) = await w.StartAsync(a => a.MapGet("/api/chat/__unruled", () => new Unruled("x", "LEAK-1")).RequireAuthorization().AddEndpointFilter<ChatNikFilter>());
        try
        {
            var res = await c.SendAsync(Req(HttpMethod.Get, "/api/chat/__unruled", MeNik));
            Assert.Equal(HttpStatusCode.InternalServerError, res.StatusCode);
            Assert.DoesNotContain("LEAK-1", await res.Content.ReadAsStringAsync());
            Assert.Contains("LEAK-1", await Body(c, Req(HttpMethod.Get, "/api/chat/__unruled", AdmNik, admin: true)));      // an admin is not filtered
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public void Every_Chat_DTO_with_a_NIK_field_has_a_rule_and_so_does_every_type_a_chat_response_nests_them_in()
    {
        var chatDtos = typeof(MessageDto).Assembly.GetTypes()
            .Where(t => t.Namespace == "IPop.Application.Chat" && t.GetProperties().Any(ChatNikRedaction.IsNikField)).ToList();
        Assert.NotEmpty(chatDtos);
        Assert.All(chatDtos, t => Assert.Contains(t, ChatNikRedaction.RuledNikDtos));
        // The containers a response wraps them in are all handled by Apply (not refused as "unruled").
        var me = Guid.NewGuid();
        Assert.NotNull(ChatNikRedaction.Apply(new MessageResultDto(true, Msg(me, "A"), null), me, "A"));
        Assert.NotNull(ChatNikRedaction.Apply(new PinnedResultDto(true, null, SystemMessage: Msg(me, "A")), me, "A"));
        Assert.NotNull(ChatNikRedaction.Apply(new PinnedChangeDto(Guid.NewGuid(), Guid.NewGuid(), true, "x", Msg(me, "A")), me, "A"));
        Assert.NotNull(ChatNikRedaction.Apply(new List<MemberDto> { new(me, "A", "n", "member", "on") }, me, "A"));
        Assert.NotNull(ChatNikRedaction.Apply(new List<RoomMediaItemDto>(), me, "A"));
        Assert.NotNull(ChatNikRedaction.Apply(new ChatRoomDto(Guid.NewGuid(), "group", "G", null, 1, 0, [new MemberDto(me, "A", "n", "member", "on")], "owner", [new MentionUserDto(me, "A", "n", true)]), me, "A"));
    }

    [Fact]
    public async Task A_poll_that_carries_an_attachment_is_never_shown_as_the_media_caption()
    {
        // The UI cannot attach a file to a poll, the API can: the gallery's caption is the message text, which for a poll is its voter list.
        using var w = new ChatNikPrivacyWorld();
        var poll = w.T.AddMessage(w.Group.Id, w.Ra.Id, w.LegacyPoll.Content);
        w.T.Db.ChatAttachments.Add(new IPop.Core.Entities.ChatAttachment { Id = Guid.NewGuid(), MessageId = poll.Id, FileName = "p.png", FileSize = 1, MimeType = "image/png", SynologyServer = "local", SynologyPath = "chat-files/p.png", Width = 1, Height = 1, CreatedAt = DateTime.UtcNow });
        w.T.Db.SaveChanges();
        var items = await new IPop.Infrastructure.Chat.ChatService(w.T.Verify()).GetRoomMediaAsync(w.Group.Id, w.Me.Id, default, 50);
        var item = items.Single(i => i.MessageId == poll.Id);
        Assert.Null(item.Caption);
        Assert.Equal("photo of the belt", items.Single(i => i.MessageId == w.WithPhoto.Id).Caption);      // an ordinary caption is untouched
    }
}
