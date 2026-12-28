using System.Security.Claims;
using System.Text.Json;
using IPop.Api.Chat;
using IPop.Application.Chat;
using IPop.Application.Chat.Mentions;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Xunit;

namespace IPop.Tests;

/// Item 237 step B1 (additive): every Chat identity that used to be a NIK now also travels as a user id, and poll voters are
/// stored/read as ids. The real ChatService over SQLite and the real ChatHub; the NIK fields are still there for older clients.
public class ChatUserIdFieldsTests
{
    private const string Poll = """[poll]{"Question":"Lunch?","Options":["Rice","Noodles"],"AllowMultiple":false,"Votes":{}}""";

    private static (User A, User B, User C, ChatRoom Group) Group(TestDb t)
    {
        var a = t.AddUser("A1"); var b = t.AddUser("B1"); var c = t.AddUser("C1");
        var room = t.AddRoom("group", "G");
        foreach (var u in new[] { a, b, c }) t.AddMember(room.Id, u.Id);
        return (a, b, c, room);
    }

    private static Dictionary<string, List<string>> Votes(string content)
    {
        using var doc = JsonDocument.Parse(content["[poll]".Length..]);
        return doc.RootElement.GetProperty("Votes").Deserialize<Dictionary<string, List<string>>>()!;
    }

    // ── MentionedUserIds ──

    [Fact]
    public async Task Messages_carry_MentionedUserIds_next_to_MentionedNiks_on_send_and_on_history()
    {
        using var t = new TestDb();
        var (a, b, c, room) = Group(t);
        var sent = await t.NewChatService().SendMessageAsync(a.Id,
            new SendMessageRequest(room.Id, $"hey @[{b.Name}](u:{b.Id:D})", Guid.NewGuid(), null, null), default);
        await t.NewChatService().SendMessageAsync(a.Id, new SendMessageRequest(room.Id, "plain", Guid.NewGuid(), null, null), default);

        Assert.Equal([b.Id], sent.Message!.MentionedUserIds);
        Assert.Equal(["B1"], sent.Message.MentionedNiks);                       // old clients keep reading the NIK
        var page = await t.NewChatService().GetMessagesAsync(room.Id, c.Id, 1, 50, default);
        Assert.Equal([b.Id], page.Items.Single(m => m.Id == sent.Message.Id).MentionedUserIds);
        Assert.Empty(page.Items.Single(m => m.Content == "plain").MentionedUserIds!);
    }

    [Fact]
    public async Task An_all_mention_lists_nobody_by_id()
    {
        using var t = new TestDb();
        var (a, _, c, room) = Group(t);
        var sent = await t.NewChatService().SendMessageAsync(a.Id,
            new SendMessageRequest(room.Id, "@[all](all) lunch", Guid.NewGuid(), null, null), default);
        Assert.True(sent.Message!.MentionsAll);
        Assert.Empty(sent.Message.MentionedUserIds!);
        var page = await t.NewChatService().GetMessagesAsync(room.Id, c.Id, 1, 50, default);
        Assert.Empty(page.Items.Single(m => m.Id == sent.Message.Id).MentionedUserIds!);
    }

    // ── RecipientUserId ──

    [Fact]
    public async Task Room_list_carries_the_dm_partner_id_and_groups_carry_none()
    {
        using var t = new TestDb();
        var me = t.AddUser("ME1"); var other = t.AddUser("OT1");
        var dm = t.AddRoom("dm"); t.AddMember(dm.Id, me.Id); t.AddMember(dm.Id, other.Id); t.AddMessage(dm.Id, other.Id, "hi");
        var g = t.AddRoom("group", "Finance"); t.AddMember(g.Id, me.Id); t.AddMember(g.Id, other.Id); t.AddMessage(g.Id, other.Id, "yo");

        var dms = await t.NewChatService().GetRoomsAsync(me.Id, RoomTab.Direct, 1, 50, default);
        var row = dms.Items.Single(r => r.Id == dm.Id);
        Assert.Equal(other.Id, row.RecipientUserId);
        Assert.Equal("OT1", row.RecipientNik);                                  // still sent in B1
        var groups = await t.NewChatService().GetRoomsAsync(me.Id, RoomTab.Groups, 1, 50, default);
        Assert.Null(groups.Items.Single(r => r.Id == g.Id).RecipientUserId);
    // (SearchRoomsAsync fills RecipientUserId the same way, but its ILike is Npgsql-only and cannot run on SQLite.)
    }

    // ── Polls ──

    [Fact]
    public async Task A_new_vote_is_stored_as_the_user_id_and_toggles_off_again()
    {
        using var t = new TestDb();
        var (a, b, _, room) = Group(t);
        var poll = t.AddMessage(room.Id, a.Id, Poll);

        var voted = await t.NewChatService().VotePollAsync(b.Id, poll.Id, 0, default);
        Assert.Equal([b.Id.ToString()], Votes(voted.Message!.Content)["0"]);
        Assert.Equal([b.Id.ToString()], Votes(t.Verify().ChatMessages.Single(m => m.Id == poll.Id).Content)["0"]);
        Assert.DoesNotContain("B1", t.Verify().ChatMessages.Single(m => m.Id == poll.Id).Content);

        var undone = await t.NewChatService().VotePollAsync(b.Id, poll.Id, 0, default);
        Assert.Empty(Votes(undone.Message!.Content));
    }

    [Fact]
    public async Task A_legacy_NIK_vote_is_read_as_the_user_id_and_the_stored_row_is_not_rewritten_by_a_read()
    {
        using var t = new TestDb();
        var (a, b, c, room) = Group(t);
        var legacy = Poll.Replace("\"Votes\":{}", "\"Votes\":{\"0\":[\"B1\",\"A1\"],\"1\":[\"GONE9\"]}");
        var poll = t.AddMessage(room.Id, a.Id, legacy);

        var page = await t.NewChatService().GetMessagesAsync(room.Id, c.Id, 1, 50, default);
        var seen = page.Items.Single(m => m.Id == poll.Id).Content;

        var votes = Votes(seen);
        Assert.Equal([b.Id.ToString(), a.Id.ToString()], votes["0"]);
        Assert.DoesNotContain("B1", seen);
        Assert.DoesNotContain("A1", seen);
        Assert.DoesNotContain("GONE9", seen);                                  // a NIK nobody owns any more is not echoed either
        var orphan = Assert.Single(votes["1"]);
        Assert.False(Guid.TryParse(orphan, out _));                            // opaque token, still counted as one voter
        Assert.Equal(legacy, t.Verify().ChatMessages.Single(m => m.Id == poll.Id).Content);   // reading never writes
    }

    [Fact]
    public async Task A_legacy_voter_who_votes_again_swaps_their_NIK_entry_for_the_id_without_double_counting()
    {
        using var t = new TestDb();
        var (a, b, _, room) = Group(t);
        var poll = t.AddMessage(room.Id, a.Id, Poll.Replace("\"Votes\":{}", "\"Votes\":{\"0\":[\"B1\"]}"));

        var switched = await t.NewChatService().VotePollAsync(b.Id, poll.Id, 1, default);   // single choice: moves 0 -> 1
        var votes = Votes(switched.Message!.Content);
        Assert.False(votes.ContainsKey("0"));
        Assert.Equal([b.Id.ToString()], votes["1"]);
        var stored = t.Verify().ChatMessages.Single(m => m.Id == poll.Id).Content;
        Assert.DoesNotContain("B1", stored);

        // Toggling the legacy vote off (same option) removes the NIK entry.
        var poll2 = t.AddMessage(room.Id, a.Id, Poll.Replace("\"Votes\":{}", "\"Votes\":{\"0\":[\"B1\"]}"));
        var off = await t.NewChatService().VotePollAsync(b.Id, poll2.Id, 0, default);
        Assert.Empty(Votes(off.Message!.Content));
    }

    [Fact]
    public void PollVotes_leaves_ids_and_non_polls_untouched_and_maps_NIKs_case_insensitively()
    {
        var id = Guid.NewGuid();
        var withId = Poll.Replace("\"Votes\":{}", $"\"Votes\":{{\"0\":[\"{id}\"]}}");
        Assert.Same(withId, PollVotes.Normalize(withId, null));
        Assert.Same("hello @[x](u:1)", PollVotes.Normalize("hello @[x](u:1)", null));
        Assert.Same(Poll, PollVotes.Normalize(Poll, null));
        Assert.Empty(PollVotes.LegacyKeys(withId));

        var map = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase) { ["ab-1"] = id };
        var mixed = Poll.Replace("\"Votes\":{}", "\"Votes\":{\"0\":[\"AB-1\",\"ab-1\"]}");
        Assert.Equal(["AB-1", "ab-1"], PollVotes.LegacyKeys(mixed).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal([id.ToString()], Votes(PollVotes.Normalize(mixed, map))["0"]);   // both spellings are one voter
    }

    [Fact]
    public void A_poll_is_never_projected_as_text_in_pins_saved_and_previews()
    {
        var legacy = Poll.Replace("\"Votes\":{}", "\"Votes\":{\"0\":[\"B1\"]}");
        Assert.Equal("📊 Poll", MentionPlainText.Project(legacy, 120));
        Assert.Equal("📊 Poll", MentionPlainText.Project(legacy));
        var id = Guid.NewGuid();
        Assert.Equal("plain @Ann", MentionPlainText.Project($"plain @[Ann](u:{id:D})"));
    }

    // ── Mention markup ──

    private sealed class Dir(Dictionary<Guid, (string Nik, string Name)> map) : IMentionDirectory
    {
        public bool TryResolve(Guid id, out string nik, out string name, out bool active)
        {
            if (map.TryGetValue(id, out var v)) { nik = v.Nik; name = v.Name; active = true; return true; }
            nik = name = ""; active = false; return false;
        }
    }

    [Fact]
    public void Mention_spans_carry_data_userid_and_data_nik_only_while_the_directory_has_a_nik()
    {
        var id = Guid.NewGuid(); var me = Guid.NewGuid();
        var withNik = MentionRenderer.ToHtml($"@[Ann Lee](u:{id:D})", new Dir(new() { [id] = ("N-7", "Ann Lee") }), true, null, null);
        Assert.Contains($"data-userid=\"{id:D}\"", withNik);
        Assert.Contains("data-nik=\"N-7\"", withNik);
        var blank = MentionRenderer.ToHtml($"@[Ann Lee](u:{id:D})", new Dir(new() { [id] = ("", "Ann Lee") }), true, null, null);
        Assert.Contains($"data-userid=\"{id:D}\"", blank);
        Assert.DoesNotContain("data-nik", blank);

        // "me" matches on the user id alone (no NIK needed) and on the legacy NIK for older callers.
        Assert.Contains("user-mention me\"", MentionRenderer.ToHtml($"@[Ann Lee](u:{me:D})", new Dir(new() { [me] = ("", "Ann Lee") }), true, null, null, me));
        Assert.Contains("user-mention me\"", MentionRenderer.ToHtml($"@[Ann Lee](u:{id:D})", new Dir(new() { [id] = ("N-7", "Ann Lee") }), true, "n-7", null));
        Assert.DoesNotContain(" me\"", blank);
    }

    [Fact]
    public void Legacy_at_name_text_resolves_to_the_member_by_id()
    {
        var id = Guid.NewGuid();
        var html = MentionRenderer.ToHtml("hi @Ann Lee ok", new Dir([]), true, null, [new LegacyMention("", "Ann Lee", id)]);
        Assert.Contains($"data-userid=\"{id:D}\"", html);
        Assert.Contains("legacy", html);
        Assert.DoesNotContain("data-nik", html);
    }

    // ── Typing (real ChatHub) ──

    public class TypingNotifier : System.Reflection.DispatchProxy
    {
        public readonly List<(Guid Room, Guid UserId, string Nik, string Name, bool Typing)> Calls = [];
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a)
        {
            if (m?.Name == nameof(IChatNotifier.NotifyTypingAsync))
                Calls.Add(((Guid)a![0]!, (Guid)a[1]!, (string)a[2]!, (string)a[3]!, (bool)a[4]!));
            return Task.CompletedTask;
        }
    }

    private sealed class Ctx(ClaimsPrincipal user) : HubCallerContext
    {
        public override string ConnectionId => "c1";
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => user;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => default;
        public override void Abort() { }
    }

    private sealed class Perms : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string code, string? dept, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class Realtime : IRealtime
    {
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task Typing_events_carry_the_user_id_and_the_name_never_falls_back_to_the_NIK()
    {
        using var t = new TestDb();
        var (a, _, _, room) = Group(t);
        var notifier = System.Reflection.DispatchProxy.Create<IChatNotifier, TypingNotifier>();
        ChatHub Hub(ClaimsPrincipal p) => new(new ChatService(t.Db), notifier, t.Db, new Perms(), new Realtime()) { Context = new Ctx(p) };

        await Hub(new(new ClaimsIdentity([new Claim("sub", a.Id.ToString()), new Claim("nik", a.Nik)], "test"))).StartTyping(room.Id);
        // A token that carries only the user id (no nik claim) can type too, and still never shows a NIK.
        var ghost = t.AddUser("GH-9"); t.AddMember(room.Id, ghost.Id);
        await Hub(new(new ClaimsIdentity([new Claim("sub", ghost.Id.ToString())], "test"))).StopTyping(room.Id);

        var calls = ((TypingNotifier)(object)notifier).Calls;
        Assert.Equal((room.Id, a.Id, "A1", a.Name, true), calls[0]);
        Assert.Single(calls, c => c.UserId == ghost.Id && !c.Typing);
        var g = calls.Single(c => c.UserId == ghost.Id);
        Assert.Equal("", g.Nik);
        Assert.Equal(ghost.Name, g.Name);
    }
}
