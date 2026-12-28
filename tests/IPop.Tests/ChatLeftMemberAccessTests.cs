using IPop.Api.Endpoints;
using IPop.Application.Chat;
using IPop.Core.Entities;
using IPop.Infrastructure.Badges;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// Someone who left a group, or was removed from it, reads nothing of it any more: not the old messages that mention them
/// (GET /api/chat/mentions/unread), not its row in the archived list, nor any other Chat read.
public class ChatLeftMemberAccessTests
{
    private sealed class World : IDisposable
    {
        public readonly TestDb T = new();
        public readonly User Owner, Me;
        public readonly ChatRoom Group, Other;
        public readonly ChatMessage Mention;

        public World()
        {
            (Owner, Me) = (T.AddUser("LM_OWNER"), T.AddUser("LM_ME"));
            (Group, Other) = (T.AddRoom("group", "Secret group"), T.AddRoom("group", "Still here"));
            foreach (var room in new[] { Group, Other })
            {
                T.AddMember(room.Id, Owner.Id, "owner");
                T.AddMember(room.Id, Me.Id);
            }
            Mention = AddMention(Group, "salary list for @me", -10);
            AddMention(Other, "lunch @me", -5);
        }

        public ChatMessage AddMention(ChatRoom room, string text, int minutes)
        {
            var m = T.AddMessage(room.Id, Owner.Id, text, at: DateTime.UtcNow.AddMinutes(minutes));
            T.Db.ChatMentions.Add(new ChatMention { Id = Guid.NewGuid(), MessageId = m.Id, UserId = Me.Id, CreatedAt = m.CreatedAt });
            T.Db.SaveChanges();
            return m;
        }

        public IChatService Svc() => T.NewChatService();
        public Task<PagedResult<MessageDto>> Mentions() => Svc().GetUnreadMentionsAsync(Me.Id, 1, 20, default);
        public Task<int> Badge() => new ChatBadgeProvider(T.Verify()).CountAsync(Me.Id, default);

        public async Task GoAsync(bool removed)
        {
            var r = removed
                ? await Svc().RemoveMemberAsync(Owner.Id, Group.Id, Me.Id, default)
                : await Svc().LeaveGroupAsync(Me.Id, Group.Id, default);
            Assert.True(r.Success, r.Error);
        }

        public void Dispose() => T.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unread_mentions_of_a_group_go_when_its_member_goes(bool removed)
    {
        using var w = new World();
        Assert.Equal(2, (await w.Mentions()).TotalCount);
        Assert.Equal(2, await w.Badge());

        await w.GoAsync(removed);

        var left = await w.Mentions();
        Assert.Equal(1, left.TotalCount);   // the total too: the page count must not betray the hidden one
        Assert.Equal("lunch @me", Assert.Single(left.Items).Content);
        Assert.Equal(1, await w.Badge());
    }

    [Fact]
    public async Task Back_in_the_group_the_history_is_readable_but_only_new_mentions_are_unread()
    {
        using var w = new World();
        await w.GoAsync(removed: true);
        Assert.True((await w.Svc().AddMemberAsync(w.Owner.Id, w.Group.Id, w.Me.Id, default)).Success);

        // AddMemberAsync starts the read position at the moment they join: nothing older counts as unread.
        Assert.DoesNotContain((await w.Mentions()).Items, m => m.RoomId == w.Group.Id);
        Assert.Equal(1, await w.Badge());
        Assert.Contains((await w.Svc().GetMessagesAsync(w.Group.Id, w.Me.Id, 1, 50, default)).Items, m => m.Id == w.Mention.Id);

        // Two membership rows now (the closed one and the live one): a new mention still comes once.
        var fresh = w.AddMention(w.Group, "welcome back @me", 1);
        var mentions = await w.Mentions();
        Assert.Equal(2, mentions.TotalCount);
        Assert.Single(mentions.Items, m => m.Id == fresh.Id);
    }

    [Fact]
    public async Task History_cleared_before_leaving_stays_cleared_after_coming_back()
    {
        using var w = new World();
        Assert.True((await w.Svc().ClearRoomHistoryAsync(w.Me.Id, w.Group.Id, default)).Success);
        await w.GoAsync(removed: false);
        Assert.True((await w.Svc().AddMemberAsync(w.Owner.Id, w.Group.Id, w.Me.Id, default)).Success);

        Assert.DoesNotContain((await w.Svc().GetMessagesAsync(w.Group.Id, w.Me.Id, 1, 50, default)).Items, m => m.Id == w.Mention.Id);
        Assert.DoesNotContain((await w.Mentions()).Items, m => m.RoomId == w.Group.Id);
    }

    [Fact]
    public async Task A_group_I_archived_keeps_its_mentions_while_I_am_in_it()
    {
        using var w = new World();
        Assert.True((await w.Svc().ArchiveRoomAsync(w.Me.Id, w.Group.Id, default)).Success);
        Assert.Equal(2, (await w.Mentions()).TotalCount);
        Assert.Equal(w.Group.Id, Assert.Single((await w.Svc().GetArchivedRoomsAsync(w.Me.Id, 1, 50, default)).Items).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_archived_group_leaves_the_archived_list_when_its_member_goes(bool removed)
    {
        using var w = new World();
        Assert.True((await w.Svc().ArchiveRoomAsync(w.Me.Id, w.Group.Id, default)).Success);

        await w.GoAsync(removed);

        var archived = await w.Svc().GetArchivedRoomsAsync(w.Me.Id, 1, 50, default);
        Assert.Empty(archived.Items);   // its name and last activity
        Assert.Equal(0, archived.TotalCount);
        Assert.DoesNotContain((await w.Mentions()).Items, m => m.RoomId == w.Group.Id);
    }

    [Fact]
    public async Task A_closed_group_has_no_unread_mentions()
    {
        using var w = new World();
        await w.T.Db.ChatRooms.Where(r => r.Id == w.Group.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.IsActive, false));   // a deleted project's room
        Assert.Equal(1, (await w.Mentions()).TotalCount);   // no chat list or badge has the room, so nobody could ever read them
        Assert.Equal(1, await w.Badge());
    }

    /// Every other Chat read by room or message id, for someone who saved, pinned and could open it all a moment ago.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nothing_else_of_the_group_is_readable_after_going(bool removed)
    {
        using var w = new World();
        var (me, room, msg) = (w.Me.Id, w.Group.Id, w.Mention.Id);
        var file = new ChatAttachment { Id = Guid.NewGuid(), MessageId = msg, FileName = "a.png", MimeType = "image/png", SynologyServer = "local", SynologyPath = "chat-files/a.png", CreatedAt = DateTime.UtcNow };
        w.T.Db.ChatAttachments.Add(file);
        var reply = w.T.AddMessage(room, w.Owner.Id, "in the thread");
        reply.ThreadParentId = msg;
        w.T.Db.SaveChanges();
        Assert.True((await w.Svc().SaveMessageAsync(me, msg, default)).Success);
        var copy = await w.Svc().ForwardMessageAsync(w.Owner.Id, msg, w.Other.Id, Guid.NewGuid(), default);
        Assert.True(copy.Success, copy.Error);

        async Task<int[]> ReadsAsync() =>
        [
            (await w.Svc().GetMessagesAsync(room, me, 1, 50, default)).TotalCount,
            (await w.Svc().GetThreadRepliesAsync(msg, me, 1, 50, default)).TotalCount,
            (await w.Svc().GetRoomAttachmentsAsync(room, me, default)).Count,
            (await w.Svc().GetRoomMediaAsync(room, me, default)).Count,
            (await w.Svc().GetSavedMessagesAsync(me, default)).Count,
            (await w.Svc().GetRoomAsync(room, me, default)) is null ? 0 : 1,
            (await w.Svc().GetRoomsAsync(me, RoomTab.Groups, 1, 50, default)).Items.Count(r => r.Id == room),
            (await w.Svc().GetSeenDetailAsync(me, msg, default)).ActiveMemberCount,
            (await w.Svc().GetForwardOriginAsync(me, copy.Message!.Id, default))?.MessageId is null ? 0 : 1,
            await ChatEndpoints.CanAccessAttachmentAsync(w.T.Verify(), file, me, default) ? 1 : 0,
        ];

        Assert.All(await ReadsAsync(), n => Assert.True(n > 0));   // all open while in the group
        await w.GoAsync(removed);
        Assert.All(await ReadsAsync(), n => Assert.Equal(0, n));
        Assert.False((await w.Svc().ForwardMessageAsync(me, msg, w.Other.Id, Guid.NewGuid(), default)).Success);
    }
}
