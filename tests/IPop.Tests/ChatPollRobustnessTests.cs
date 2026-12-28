using System.Text.Json;
using IPop.Application.Chat;
using IPop.Core.Entities;
using Xunit;

namespace IPop.Tests;

/// A poll's Content is JSON typed by a sender and read back for EVERY member of the room. One malformed poll must never take the room
/// down (history, send, vote), and a sender cannot plant a voter list. Real ChatService over SQLite.
public class ChatPollRobustnessTests
{
    private const string Ok = """[poll]{"Question":"Lunch?","Options":["Rice","Noodles"],"AllowMultiple":false,"Votes":{}}""";

    public static TheoryData<string> Broken => new()
    {
        """[poll]{"Question":"q","Options":["a","b"],"Votes":{"0":[123]}}""",                       // number where a voter belongs
        """[poll]{"Question":"q","Options":["a","b"],"Votes":{"0":[{"x":1}]}}""",                    // object
        """[poll]{"Question":"q","Options":["a","b"],"Votes":{"0":[null]}}""",                       // null
        """[poll]{"Question":"q","Options":["a","b"],"Votes":{"0":[["B1"]]}}""",                     // nested array
        """[poll]{"Question":"q","Options":["a","b"],"Votes":{"0":"B1","1":5,"2":null}}""",         // voters not a list
        """[poll]{"Question":"q","Options":["a","b"],"Votes":[1,2]}""",                              // Votes not an object
        """[poll]{"Question":"q","Options":["a","b"],"Votes":"B1"}""",
        """[poll]["not","an","object"]""",
        """[poll]{"Votes":{"0":["B1"],"0":["B1"]}}""",                                               // duplicate key
        "[poll]{not json",
        "[poll]",
        """[poll]{"Question":"q","AllowMultiple":"yes","Options":"ab","Votes":{"0":[true,1.5,"B1"]}}""",
        "[poll]" + string.Concat(Enumerable.Repeat("[", 200)) + string.Concat(Enumerable.Repeat("]", 200)),   // depth bomb
    };

    private static (TestDb T, User Attacker, User Member, ChatRoom Room) Seed()
    {
        var t = new TestDb();
        var a = t.AddUser("AT1"); var m = t.AddUser("B1");
        var room = t.AddRoom("group", "G"); t.AddMember(room.Id, a.Id); t.AddMember(room.Id, m.Id);
        return (t, a, m, room);
    }

    [Theory]
    [MemberData(nameof(Broken))]
    public async Task A_broken_poll_in_the_database_never_breaks_history_for_anyone_and_other_messages_still_show(string content)
    {
        var (t, attacker, member, room) = Seed();
        using var _ = t;
        t.AddMessage(room.Id, member.Id, "before");
        var poll = t.AddMessage(room.Id, attacker.Id, content);
        t.AddMessage(room.Id, member.Id, "after");

        var page = await t.NewChatService().GetMessagesAsync(room.Id, member.Id, 1, 50, default);

        Assert.Equal(3, page.Items.Count);
        Assert.Contains(page.Items, m => m.Content == "before");
        Assert.Contains(page.Items, m => m.Content == "after");
        Assert.Contains(page.Items, m => m.Id == poll.Id);
        // A poll the server could read never leaks its raw voter keys (unreadable text is the sender's own and shown as typed).
        if (PollVotes.Parse(content) is not null)
            Assert.DoesNotContain("B1", page.Items.Single(m => m.Id == poll.Id).Content);
    }

    [Theory]
    [MemberData(nameof(Broken))]
    public async Task A_broken_poll_does_not_break_vote_replay_forward_or_threads(string content)
    {
        var (t, attacker, member, room) = Seed();
        using var _ = t;
        var poll = t.AddMessage(room.Id, attacker.Id, content);
        var svc = () => t.NewChatService();

        var vote = await svc().VotePollAsync(member.Id, poll.Id, 0, default);   // may refuse, must not throw
        Assert.NotNull(vote);
        var other = t.AddRoom("group", "H"); t.AddMember(other.Id, member.Id);
        var fwd = await svc().ForwardMessageAsync(member.Id, poll.Id, other.Id, default);
        Assert.NotNull(fwd);
        var reply = await svc().GetThreadRepliesAsync(poll.Id, member.Id, 1, 50, default);
        Assert.NotNull(reply);
        var again = await svc().GetMessagesAsync(other.Id, member.Id, 1, 50, default);
        Assert.NotNull(again);
    }

    [Theory]
    [MemberData(nameof(Broken))]
    public async Task A_malformed_poll_cannot_be_sent_by_a_member_or_as_a_thread_reply(string content)
    {
        var (t, attacker, member, room) = Seed();
        using var _ = t;
        var res = await t.NewChatService().SendMessageAsync(attacker.Id, new SendMessageRequest(room.Id, content, Guid.NewGuid(), null, null), default);
        Assert.False(res.Success);
        Assert.Equal("invalid_poll", res.Error);
        var parent = t.AddMessage(room.Id, member.Id, "parent");
        var thread = await t.NewChatService().SendThreadReplyAsync(attacker.Id, parent.Id, new SendMessageRequest(room.Id, content, Guid.NewGuid(), null, null), default);
        Assert.Equal("invalid_poll", thread.Error);
        Assert.Empty(t.Verify().ChatMessages.Where(m => m.Content == content));       // nothing stored
        // ...so the history still reads for everybody.
        Assert.NotNull(await t.NewChatService().GetMessagesAsync(room.Id, member.Id, 1, 50, default));
    }

    [Theory]
    [InlineData("""[poll]{"Question":"q","Options":["a","b"],"Votes":{"0":["B1"]}}""")]       // planted voter list
    [InlineData("""[poll]{"Question":"q","Options":["a"],"Votes":{}}""")]                      // one option
    [InlineData("""[poll]{"Question":"","Options":["a","b"]}""")]                              // no question
    public async Task A_poll_with_planted_votes_or_too_few_options_is_refused(string content)
    {
        var (t, attacker, _, room) = Seed();
        using var _t = t;
        var res = await t.NewChatService().SendMessageAsync(attacker.Id, new SendMessageRequest(room.Id, content, Guid.NewGuid(), null, null), default);
        Assert.Equal("invalid_poll", res.Error);
    }

    [Theory]
    [InlineData(Ok)]
    [InlineData("""[poll]{"Question":"Lunch?","Options":["Rice","Noodles"]}""")]               // no Votes yet
    [InlineData("""[poll]{"Question":"Lunch?","Options":["Rice","Noodles"],"AllowMultiple":true,"Votes":{}}""")]
    public async Task A_well_formed_new_poll_is_still_accepted_and_voting_works(string content)
    {
        var (t, attacker, member, room) = Seed();
        using var _t = t;
        var sent = await t.NewChatService().SendMessageAsync(attacker.Id, new SendMessageRequest(room.Id, content, Guid.NewGuid(), null, null), default);
        Assert.True(sent.Success, sent.Error);
        var vote = await t.NewChatService().VotePollAsync(member.Id, sent.Message!.Id, 1, default);
        Assert.True(vote.Success, vote.Error);
        using var doc = JsonDocument.Parse(vote.Message!.Content["[poll]".Length..]);
        Assert.Equal(member.Id.ToString(), doc.RootElement.GetProperty("Votes").GetProperty("1")[0].GetString());
    }

    [Fact]
    public void Unreadable_entries_are_dropped_not_echoed_and_readable_ones_survive()
    {
        var id = Guid.NewGuid();
        var content = """[poll]{"Question":"q","Options":["a","b"],"Votes":{"0":[123,"ID",null,["B1"],{"x":1}],"1":"oops"} }""".Replace("ID", id.ToString());
        var seen = PollVotes.Normalize(content, null);
        using var doc = JsonDocument.Parse(seen["[poll]".Length..]);
        var votes = doc.RootElement.GetProperty("Votes");
        Assert.Equal([id.ToString()], votes.GetProperty("0").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(0, votes.GetProperty("1").GetArrayLength());
        Assert.DoesNotContain("B1", seen);
        Assert.Empty(PollVotes.LegacyKeys(content));
    }

    // ── Non-blocking from the review: every path that returns one message maps legacy NIK voters to ids ──

    [Fact]
    public async Task A_forwarded_legacy_poll_shows_ids_in_the_forward_response_too_not_opaque_tokens()
    {
        var (t, attacker, member, room) = Seed();
        using var _t = t;
        var legacy = Ok.Replace("\"Votes\":{}", "\"Votes\":{\"0\":[\"B1\",\"AT1\"]}");
        var poll = t.AddMessage(room.Id, attacker.Id, legacy);
        var other = t.AddRoom("group", "H"); t.AddMember(other.Id, member.Id);

        var fwd = await t.NewChatService().ForwardMessageAsync(member.Id, poll.Id, other.Id, default);

        Assert.True(fwd.Success, fwd.Error);
        using var doc = JsonDocument.Parse(fwd.Message!.Content["[poll]".Length..]);
        Assert.Equal([member.Id.ToString(), attacker.Id.ToString()], doc.RootElement.GetProperty("Votes").GetProperty("0").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.DoesNotContain("B1", fwd.Message.Content);
        Assert.DoesNotContain("x-", fwd.Message.Content);
    }

    [Fact]
    public async Task A_batch_of_messages_with_many_polls_resolves_legacy_voters_with_one_pass()
    {
        var (t, attacker, member, room) = Seed();
        using var _t = t;
        for (var i = 0; i < 5; i++) t.AddMessage(room.Id, attacker.Id, Ok.Replace("\"Votes\":{}", "\"Votes\":{\"0\":[\"B1\"],\"1\":[\"AT1\"]}"));
        var page = await t.NewChatService().GetMessagesAsync(room.Id, member.Id, 1, 50, default);
        Assert.All(page.Items.Where(m => m.Content.StartsWith("[poll]")), m =>
        {
            Assert.Contains(member.Id.ToString(), m.Content);
            Assert.Contains(attacker.Id.ToString(), m.Content);
            Assert.DoesNotContain("B1", m.Content);
        });
    }

    // ── Every other way to write Content: edit, thread edit, emergency, forward of typed text ──

    public static TheoryData<string> PollsAMemberMightTypeIn => new()
    {
        """[poll]{"Question":"q","Options":["a","b"],"AllowMultiple":false,"Votes":{"0":["B1","C1","D1"]}}""",     // planted voters
        Ok,                                                                                                         // even a well-formed empty poll: a message never BECOMES a poll
        """[poll]{"Votes":{"0":[1]}}""",
        "[poll]{not json",
    };

    [Theory]
    [MemberData(nameof(PollsAMemberMightTypeIn))]
    public async Task Editing_a_text_message_into_a_poll_is_refused_and_the_text_stays(string poll)
    {
        var (t, author, member, room) = Seed();
        using var _t = t;
        var msg = t.AddMessage(room.Id, author.Id, "hello");

        var edit = await t.NewChatService().EditMessageAsync(author.Id, msg.Id, poll, default);

        Assert.False(edit.Success);
        Assert.Equal("not_editable", edit.Error);
        Assert.Equal("hello", t.Verify().ChatMessages.Single(m => m.Id == msg.Id).Content);
        Assert.Empty(t.Verify().ChatMessageEdits);
        var page = await t.NewChatService().GetMessagesAsync(room.Id, member.Id, 1, 50, default);
        Assert.DoesNotContain(page.Items, m => m.Content.StartsWith("[poll]"));
    }

    [Theory]
    [MemberData(nameof(PollsAMemberMightTypeIn))]
    public async Task Editing_a_thread_reply_into_a_poll_is_refused_too(string poll)
    {
        var (t, author, member, room) = Seed();
        using var _t = t;
        var parent = t.AddMessage(room.Id, member.Id, "parent");
        var reply = await t.NewChatService().SendThreadReplyAsync(author.Id, parent.Id, new SendMessageRequest(room.Id, "in thread", Guid.NewGuid(), null, null), default);
        Assert.True(reply.Success, reply.Error);

        var edit = await t.NewChatService().EditMessageAsync(author.Id, reply.Message!.Id, poll, default);

        Assert.Equal("not_editable", edit.Error);
        Assert.Equal("in thread", t.Verify().ChatMessages.Single(m => m.Id == reply.Message.Id).Content);
    }

    [Fact]
    public async Task Ordinary_edits_of_a_message_and_of_a_thread_reply_still_work()
    {
        var (t, author, _, room) = Seed();
        using var _t = t;
        var msg = t.AddMessage(room.Id, author.Id, "hello");
        var edited = await t.NewChatService().EditMessageAsync(author.Id, msg.Id, "hello again, poll later [poll] not at the start", default);
        Assert.True(edited.Success, edited.Error);
        Assert.Equal("hello again, poll later [poll] not at the start", edited.Message!.Content);

        var reply = await t.NewChatService().SendThreadReplyAsync(author.Id, msg.Id, new SendMessageRequest(room.Id, "r1", Guid.NewGuid(), null, null), default);
        var re = await t.NewChatService().EditMessageAsync(author.Id, reply.Message!.Id, "r2", default);
        Assert.True(re.Success, re.Error);
        Assert.Equal("r2", re.Message!.Content);
    }

    [Fact]
    public async Task The_edit_cannot_be_used_to_ask_which_NIK_belongs_to_whom()
    {
        // The review's scenario: "hello" -> a poll listing B1 (a real NIK) and ZZ9 (nobody). Nothing comes back, nothing is stored.
        var (t, author, member, room) = Seed();
        using var _t = t;
        var msg = t.AddMessage(room.Id, author.Id, "hello");
        var edit = await t.NewChatService().EditMessageAsync(author.Id, msg.Id,
            """[poll]{"Question":"q","Options":["a","b"],"Votes":{"0":["B1","ZZ9"]}}""", default);
        Assert.False(edit.Success);
        Assert.Null(edit.Message);
        var page = await t.NewChatService().GetMessagesAsync(room.Id, member.Id, 1, 50, default);
        Assert.DoesNotContain(member.Id.ToString(), string.Concat(page.Items.Select(m => m.Content)));
    }

    [Fact]
    public async Task An_emergency_banner_is_never_a_poll_but_a_normal_one_is_sent()
    {
        var (t, _, member, _) = Seed();
        using var _t = t;
        var owner = t.AddUser("OW1");
        var room = t.AddRoom("group", "Ops"); t.AddMember(room.Id, owner.Id, "owner"); t.AddMember(room.Id, member.Id);

        var bad = await t.NewChatService().SendEmergencyBroadcastAsync(owner.Id, room.Id, Ok.Replace("\"Votes\":{}", "\"Votes\":{\"0\":[\"B1\"]}"), default);
        Assert.Equal("invalid_poll", bad.Error);
        Assert.Equal("invalid_poll", (await t.NewChatService().SendEmergencyBroadcastAsync(owner.Id, room.Id, Ok, default)).Error);
        Assert.Empty(t.Verify().ChatMessages.Where(m => m.Type == "emergency"));

        var good = await t.NewChatService().SendEmergencyBroadcastAsync(owner.Id, room.Id, "Fire drill at 10:00", default);
        Assert.True(good.Success, good.Error);
    }

    [Fact]
    public async Task Forward_copies_a_real_poll_exactly_but_never_typed_text_that_turns_into_one()
    {
        var (t, author, member, room) = Seed();
        using var _t = t;
        var other = t.AddRoom("group", "H"); t.AddMember(other.Id, member.Id);
        var legacyForwardPrefix = t.AddMessage(room.Id, author.Id, """[forwarded][poll]{"Question":"q","Options":["a","b"],"Votes":{"0":["B1","C1"]}}""");
        var typedPoll = t.AddMessage(room.Id, author.Id, """[poll]{"Votes":{"0":["B1"]}}""");   // not a poll shape at all (stored by an older build)
        var real = t.AddMessage(room.Id, author.Id, Ok.Replace("\"Votes\":{}", "\"Votes\":{\"0\":[\"B1\"]}"));

        Assert.Equal("invalid_poll", (await t.NewChatService().ForwardMessageAsync(member.Id, legacyForwardPrefix.Id, other.Id, default)).Error);
        Assert.Equal("invalid_poll", (await t.NewChatService().ForwardMessageAsync(member.Id, typedPoll.Id, other.Id, default)).Error);
        var ok = await t.NewChatService().ForwardMessageAsync(member.Id, real.Id, other.Id, default);
        Assert.True(ok.Success, ok.Error);
        Assert.StartsWith("[poll]", ok.Message!.Content);
        Assert.Equal(1, t.Verify().ChatMessages.Count(m => m.RoomId == other.Id));      // only the real poll was copied
    }
}
