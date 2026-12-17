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
}
