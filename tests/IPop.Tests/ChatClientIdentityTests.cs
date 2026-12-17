using System.Reflection;
using Bunit;
using IPop.Application.Chat;
using IPop.Web.Components.Chat;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Item 237 step B2: the Chat client tells people apart by user id. A NIK of somebody else is admin-only data the server stops sending
/// (step B3), so "is it me?", "does it mention me?", typing, presence, the outbox and photos must work with every NIK field EMPTY.
public class ChatClientIdentityTests
{
    private static readonly Guid Me = ChatTestIds.Of("ME");
    private static readonly Guid Ann = ChatTestIds.Of("ANN");

    private static DirectoryEmployeeDto Self(string nik = "") => new(nik, "Me", null, null, null, null, null, null, "me@x", null, null, "on", UserId: Me);

    private static MessageDto Msg(Guid sender, string senderNik = "", IReadOnlyList<Guid>? mentionedIds = null, IReadOnlyList<string>? niks = null, bool all = false) =>
        new(Guid.NewGuid(), Guid.NewGuid(), sender, "Someone", senderNik, "text", "hi", DateTime.UtcNow, null, false, null, null, null, null, 0, null,
            [], [], niks ?? [], all, Guid.NewGuid(), MentionedUserIds: mentionedIds);

    // ── ChatIdentity ──

    [Fact]
    public void Own_message_is_recognised_by_sender_id_with_no_NIK_anywhere()
    {
        Assert.True(ChatIdentity.IsOwn(Msg(Me), Self()));
        Assert.False(ChatIdentity.IsOwn(Msg(Ann), Self()));
        Assert.False(ChatIdentity.IsOwn(Msg(Guid.Empty), Self()));             // a bubble without a sender is nobody's
        Assert.False(ChatIdentity.IsOwn(Msg(Me), (DirectoryEmployeeDto?)null));
        Assert.False(ChatIdentity.IsOwn(Msg(Me), new DirectoryEmployeeDto("", "Me", null, null, null, null, null, null, "", null, null, "on")));   // no user id yet
    }

    [Fact]
    public void A_NIK_match_alone_is_never_ownership()
    {
        // The old check compared NIKs; two messages with the same blank NIK must not both look like "mine".
        Assert.False(ChatIdentity.IsOwn(Msg(Ann, senderNik: "9-1"), Self("9-1")));
    }

    [Fact]
    public void A_mention_is_found_by_user_id_and_by_all_and_falls_back_to_NIK_only_for_an_older_server()
    {
        Assert.True(ChatIdentity.MentionsMe(Msg(Ann, mentionedIds: [Me]), Self()));
        Assert.False(ChatIdentity.MentionsMe(Msg(Ann, mentionedIds: [Ann]), Self()));
        Assert.True(ChatIdentity.MentionsMe(Msg(Ann, mentionedIds: [], all: true), Self()));
        Assert.False(ChatIdentity.MentionsMe(Msg(Ann, mentionedIds: []), Self("ME-1")));
        // An older server sends no MentionedUserIds at all: then the NIK list is the only truth.
        Assert.True(ChatIdentity.MentionsMe(Msg(Ann, niks: ["me-1"]), Self("ME-1")));
        Assert.False(ChatIdentity.MentionsMe(Msg(Ann, niks: ["ME-1"]), Self()));
        // The new field wins over a stale NIK list.
        Assert.False(ChatIdentity.MentionsMe(Msg(Ann, mentionedIds: [Ann], niks: ["ME-1"]), Self("ME-1")));
    }

    [Fact]
    public void My_own_typing_echo_is_ignored_by_user_id_and_by_NIK_only_when_the_payload_has_no_id()
    {
        Assert.True(ChatIdentity.IsMe(new TypingDto(Guid.NewGuid(), "", "Me", true, Me), Self()));
        Assert.False(ChatIdentity.IsMe(new TypingDto(Guid.NewGuid(), "", "Ann", true, Ann), Self()));
        Assert.False(ChatIdentity.IsMe(new TypingDto(Guid.NewGuid(), "ME-1", "Ann", true, Ann), Self("ME-1")));   // the id decides
        Assert.True(ChatIdentity.IsMe(new TypingDto(Guid.NewGuid(), "me-1", "Me", true), Self("ME-1")));          // old server: no id
    }

    [Fact]
    public void A_live_message_rings_the_mention_flag_and_the_incoming_event_by_user_id()
    {
        using var ctx = new BunitContext();
        var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        typeof(AuthState).GetProperty(nameof(AuthState.Me))!.SetValue(auth, Self());
        var chat = new ChatState(auth, http);
        var seen = new List<IncomingChatMessage>();
        chat.IncomingMessage += seen.Add;

        chat.OnNewMessage(Msg(Ann, mentionedIds: [Me]));                 // mentions me, every NIK field empty
        chat.OnNewMessage(Msg(Ann, mentionedIds: [Ann]));
        chat.OnNewMessage(Msg(Me));                                       // my own message from another tab: not "incoming"

        Assert.Equal([true, false], seen.Select(i => i.MentionsMe));
    }

    // ── Typing is keyed by person: two colleagues with the same name do not cancel each other ──

    [Fact]
    public void Two_people_with_the_same_display_name_have_their_own_typing_timers()
    {
        using var ctx = new BunitContext();
        var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        typeof(AuthState).GetProperty(nameof(AuthState.Me))!.SetValue(auth, Self());
        var chat = new ChatState(auth, http);
        var room = Guid.NewGuid();
        typeof(ChatState).GetProperty(nameof(ChatState.ActiveRoomId))!.SetValue(chat, (Guid?)room);
        var on = typeof(ChatState).GetMethod("OnTyping", BindingFlags.NonPublic | BindingFlags.Instance)!;

        on.Invoke(chat, [new TypingDto(room, "", "Budi", true, ChatTestIds.Of("B1")), true]);
        on.Invoke(chat, [new TypingDto(room, "", "Budi", true, ChatTestIds.Of("B2")), true]);
        var timers = (System.Collections.IDictionary)typeof(ChatState).GetField("_typingCts", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(chat)!;
        Assert.Equal(2, timers.Count);                                          // by name there would have been one
        Assert.Contains(ChatTestIds.Of("B1").ToString("D"), timers.Keys.Cast<string>());
        Assert.Equal(["Budi", "Budi"], chat.TypingUsers.ToList());              // both are listed, the same name twice
        on.Invoke(chat, [new TypingDto(room, "", "Budi", false, ChatTestIds.Of("B1")), false]);
        Assert.Equal(["Budi"], chat.TypingUsers.ToList());                      // one stopped: the other is still typing
        on.Invoke(chat, [new TypingDto(room, "", "Budi", true, ChatTestIds.Of("B1")), true]);
        Assert.Equal(2, chat.TypingUsers.Count);
        on.Invoke(chat, [new TypingDto(room, "", "Me", true, Me), true]);
        Assert.Equal(2, timers.Count);                                          // my own echo never starts one
    }

    // ── Outbox: stored under the user id; the old NIK key is read once and removed ──

    private static (BunitContext Ctx, ChatState Chat) Outbox(string nik, Action<BunitContext> js)
    {
        var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose; js(ctx);
        var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        typeof(AuthState).GetProperty(nameof(AuthState.Me))!.SetValue(auth, Self(nik));
        return (ctx, new ChatState(auth, http, drafts: null, js: ctx.JSInterop.JSRuntime));
    }

    [Fact]
    public async Task The_old_NIK_key_is_removed_only_after_the_id_key_was_written()
    {
        var legacy = ChatState.OutboxKeyPrefix + "ME-1";
        var (ctx, chat) = Outbox("ME-1", c =>
        {
            c.JSInterop.Setup<string?>("localStorage.getItem", legacy).SetResult(
                $$"""[{"TempId":"{{Guid.NewGuid()}}","Key":"{{Guid.NewGuid()}}","RoomId":"{{Guid.NewGuid()}}","Content":"keep me","State":1,"CreatedAt":"{{DateTime.UtcNow:O}}"}]""");
            c.JSInterop.SetupVoid("localStorage.setItem", _ => true).SetException(new InvalidOperationException("quota"));   // the id key cannot be written
        });
        using var _ = ctx;

        await Restore(chat);

        Assert.Contains("keep me", chat.SnapshotOutbox().Select(o => o.Content));
        Assert.DoesNotContain(ctx.JSInterop.Invocations, i => i.Identifier == "localStorage.removeItem" && (string)i.Arguments[0]! == legacy);   // the only copy survives
    }

    private static Task Restore(ChatState chat) =>
        (Task)typeof(ChatState).GetMethod("RestoreOutboxAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(chat, null)!;

    [Fact]
    public async Task The_outbox_is_read_from_the_user_id_key_first_and_never_touches_the_NIK_key_then()
    {
        var (ctx, chat) = Outbox("ME-1", c => c.JSInterop.Setup<string?>("localStorage.getItem", ChatState.OutboxKeyPrefix + Me.ToString("D")).SetResult("[]"));
        using var _ = ctx;
        await Restore(chat);
        var gets = ctx.JSInterop.Invocations.Where(i => i.Identifier == "localStorage.getItem").Select(i => (string)i.Arguments[0]!).ToList();
        Assert.Equal([ChatState.OutboxKeyPrefix + Me.ToString("D")], gets);
        Assert.DoesNotContain(ctx.JSInterop.Invocations, i => i.Identifier == "localStorage.removeItem" && ((string)i.Arguments[0]!).EndsWith("ME-1"));
    }

    [Fact]
    public async Task An_outbox_saved_under_the_NIK_key_is_restored_once_and_that_key_is_removed()
    {
        var legacy = ChatState.OutboxKeyPrefix + "ME-1";
        var (ctx, chat) = Outbox("ME-1", c => c.JSInterop.Setup<string?>("localStorage.getItem", legacy).SetResult(
            $$"""[{"TempId":"{{Guid.NewGuid()}}","Key":"{{Guid.NewGuid()}}","RoomId":"{{Guid.NewGuid()}}","Content":"unsent","State":1,"CreatedAt":"{{DateTime.UtcNow:O}}"}]"""));
        using var _ = ctx;

        await Restore(chat);

        Assert.Contains("unsent", chat.SnapshotOutbox().Select(o => o.Content));
        Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "localStorage.removeItem" && (string)i.Arguments[0]! == legacy);
        Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "localStorage.setItem" && (string)i.Arguments[0]! == ChatState.OutboxKeyPrefix + Me.ToString("D"));
    }

    [Fact]
    public async Task Without_a_user_id_nothing_is_read_or_written()
    {
        var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        using var _ = ctx;
        var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        typeof(AuthState).GetProperty(nameof(AuthState.Me))!.SetValue(auth, new DirectoryEmployeeDto("ME-1", "Me", null, null, null, null, null, null, "", null, null, "on"));
        await Restore(new ChatState(auth, http, drafts: null, js: ctx.JSInterop.JSRuntime));
        Assert.Empty(ctx.JSInterop.Invocations.Where(i => i.Identifier.StartsWith("localStorage.")));
    }

    // ── Photos and the avatar come from the user id ──

    [Fact]
    public void A_member_row_shows_the_photo_found_by_user_id_and_never_needs_a_NIK()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddScoped<PhotoViewerState>();
        AvatarPhotos.Set(new Uri("http://api.test/"), new Dictionary<string, string> { [Ann.ToString("D")] = "photo-ann" });
        try
        {
            var member = new MemberDto(Ann, "", "Ann Lee", "member", "on");
            var cut = ctx.Render<MemberRow>(p => p.Add(c => c.Member, member).Add(c => c.CurrentUserId, Me).Add(c => c.CurrentUserRole, "member"));
            Assert.Contains("http://api.test/api/photos/photo-ann", cut.Find(".pav").GetAttribute("style"));

            // Opening the profile hands out the ID, not a NIK.
            Guid? opened = null;
            var cut2 = ctx.Render<MemberRow>(p => p.Add(c => c.Member, member).Add(c => c.CurrentUserId, Me).Add(c => c.CurrentUserRole, "member")
                .Add(c => c.OnProfile, (Guid? id) => opened = id));
            cut2.Find(".grp-member").Click();
            Assert.Equal(Ann, opened);
        }
        finally { AvatarPhotos.Clear(); }
    }

    [Fact]
    public void My_own_member_row_is_recognised_by_id()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddScoped<PhotoViewerState>();
        var self = new MemberDto(Me, "", "Me", "member", "on");
        var cut = ctx.Render<MemberRow>(p => p.Add(c => c.Member, self).Add(c => c.CurrentUserId, Me).Add(c => c.CurrentUserRole, "member"));
        Assert.Contains("You", cut.Markup);
    }

    // ── Mentions: only the name finds a colleague in the picker ──

    [Fact]
    public void The_mention_picker_finds_people_by_name_not_by_NIK()
    {
        var people = new List<MemberDto> { new(Ann, "19-0110", "Ann Lee", "member", "on"), new(ChatTestIds.Of("BOB"), "19-0220", "Bob Tan", "member", "on") };
        Assert.Equal(["Ann Lee"], ComposerMentionModel.Filter(people, "ann").Select(m => m.Name));
        Assert.Empty(ComposerMentionModel.Filter(people, "19-0110"));
        Assert.Equal(2, ComposerMentionModel.Filter(people, "").Count);
    }

    [Fact]
    public void The_client_and_the_server_agree_what_a_poll_is()
    {
        Assert.True(PollVotes_IsPoll("[poll]{}"));
        Assert.False(PollVotes_IsPoll("\u200B[poll]{}"));       // a zero-width space first: text on both sides
        Assert.False(PollVotes_IsPoll(" [poll]{}"));
        Assert.False(PollVotes_IsPoll("[POLL]{}"));
    }

    private static bool PollVotes_IsPoll(string content)
    {
        var m = typeof(MessageBubble).GetMethod("IsPollMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var dto = Msg(Ann) with { Content = content };
        return (bool)m.Invoke(null, [dto])! == IPop.Application.Chat.PollVotes.IsPoll(content) && (bool)m.Invoke(null, [dto])!;
    }
}
