using System.Net;
using System.Text.Json;
using IPop.Application.Chat;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// Coming back to a group adds a new membership row next to the closed one (AddMemberAsync), so one person has several rows.
/// Over the real REST endpoints: everyone can still write, and nobody is counted, listed or mentioned twice.
public class ChatRejoinTests
{
    private const string All = "@[all](all)";
    private static string At(User u) => $"@[{u.Name}](u:{u.Id:D})";

    /// Rina goes and comes back twice: two closed rows and a live one.
    private static async Task ComeBackAsync(ChatNikPrivacyWorld w, bool removed)
    {
        for (var i = 0; i < 2; i++)
        {
            var gone = removed
                ? await w.T.NewChatService().RemoveMemberAsync(w.Me.Id, w.Group.Id, w.Ra.Id, default)
                : await w.T.NewChatService().LeaveGroupAsync(w.Ra.Id, w.Group.Id, default);
            Assert.True(gone.Success, gone.Error);
            Assert.True((await w.T.NewChatService().AddMemberAsync(w.Me.Id, w.Group.Id, w.Ra.Id, default)).Success);
        }
        using var db = w.T.Verify();
        Assert.Equal(3, await db.ChatRoomMembers.CountAsync(m => m.RoomId == w.Group.Id && m.UserId == w.Ra.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Everyone_can_write_everything(bool removed)
    {
        using var w = new ChatNikPrivacyWorld();
        await ComeBackAsync(w, removed);
        var (app, client) = await w.StartAsync();
        await using var _ = app;

        async Task<Guid> PostAsync(User who, string path, string content, Guid? file = null)
        {
            var res = await client.SendAsync(ChatNikPrivacyWorld.Req(HttpMethod.Post, path, who.Nik,
                body: new { content, idempotencyKey = Guid.NewGuid(), type = "text", attachmentIds = file is { } f ? new[] { f } : null }));
            var json = await res.Content.ReadAsStringAsync();
            Assert.True(res.StatusCode == HttpStatusCode.OK, $"{who.Name} · {content}: {(int)res.StatusCode} {json}");
            return JsonDocument.Parse(json).RootElement.GetProperty("message").GetProperty("id").GetGuid();
        }

        foreach (var who in new[] { w.Me, w.Ra, w.Bu })
        {
            var room = $"/api/chat/rooms/{w.Group.Id}/messages";
            var plain = await PostAsync(who, room, "plain");
            var all = await PostAsync(who, room, $"{All} meeting");
            var one = await PostAsync(who, room, $"{At(who == w.Ra ? w.Bu : w.Ra)} look");
            var reply = await PostAsync(who, $"/api/chat/messages/{w.Thread.Id}/thread", $"{At(who == w.Ra ? w.Bu : w.Ra)} in the thread");
            var file = new ChatAttachment { Id = Guid.NewGuid(), FileName = "a.png", MimeType = "image/png", SynologyServer = "local", SynologyPath = $"chat-files/{w.Group.Id:N}/a.png", CreatedAt = DateTime.UtcNow };
            w.T.Db.ChatAttachments.Add(file);
            w.T.Db.SaveChanges();
            var withFile = await PostAsync(who, room, "", file.Id);

            using var db = w.T.Verify();
            int Mentions(Guid id) => db.ChatMentions.Count(m => m.MessageId == id && !m.SuppressNotification);   // someone who left is recorded, silently
            Assert.Equal((0, 3, 1, 1), (Mentions(plain), Mentions(all), Mentions(one), Mentions(reply)));   // @all: the three others, once each
            Assert.Equal(withFile, db.ChatAttachments.Single(a => a.Id == file.Id).MessageId);

            var edit = await client.SendAsync(ChatNikPrivacyWorld.Req(HttpMethod.Put, $"{room}/{plain}", who.Nik, body: new { content = "plain, edited" }));
            Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nobody_is_listed_or_counted_twice(bool removed)
    {
        using var w = new ChatNikPrivacyWorld();
        await ComeBackAsync(w, removed);
        IChatService Svc() => w.T.NewChatService();

        var room = (await Svc().GetRoomAsync(w.Group.Id, w.Bu.Id, default))!;
        Assert.Equal((4, 4), (room.MemberCount, room.Members.Select(m => m.UserId).Distinct().Count()));
        // The directory names everyone who was ever here, once: the browser keys it by person, and Rina is a member again.
        Assert.Equal(room.MentionDirectory.Count, room.MentionDirectory.Select(d => d.UserId).Distinct().Count());
        Assert.True(room.MentionDirectory.Single(d => d.UserId == w.Ra.Id).IsActive);
        Assert.False(room.MentionDirectory.Single(d => d.UserId == w.Gone.Id).IsActive);

        var sent = w.T.AddMessage(w.Group.Id, w.Bu.Id, "who read this?", at: DateTime.UtcNow.AddSeconds(1));
        w.T.Db.ChatMentions.Add(new ChatMention { Id = Guid.NewGuid(), MessageId = sent.Id, UserId = w.Ra.Id, CreatedAt = sent.CreatedAt });
        w.T.Db.SaveChanges();

        var list = (await Svc().GetRoomsAsync(w.Ra.Id, RoomTab.Groups, 1, 50, default)).Items.Single(r => r.Id == w.Group.Id);
        Assert.Equal((1, true), (list.UnreadCount, list.HasUnreadMention));
        Assert.Equal(1, await new IPop.Infrastructure.Badges.ChatBadgeProvider(w.T.Verify()).CountAsync(w.Ra.Id, default)
            - w.T.Verify().ChatMessages.Count(m => m.RoomId == w.Dm.Id && m.SenderId != w.Ra.Id));
        Assert.Equal(1, (await Svc().GetUnreadMentionsAsync(w.Ra.Id, 1, 50, default)).Items.Count(m => m.Id == sent.Id));
        var history = (await Svc().GetMessagesAsync(w.Group.Id, w.Ra.Id, 1, 100, default)).Items;
        Assert.Equal(history.Count, history.Select(m => m.Id).Distinct().Count());

        Assert.True(await Svc().RecordReadAsync(w.Ra.Id, sent.Id, default));
        var seen = await Svc().GetSeenDetailAsync(w.Bu.Id, sent.Id, default);
        Assert.Equal((1, 3, 2), (seen.TotalReaders, seen.ActiveMemberCount, seen.Pending!.Count));
        var mine = (await Svc().GetMessagesAsync(w.Group.Id, w.Bu.Id, 1, 100, default)).Items.Single(m => m.Id == sent.Id);
        Assert.Equal((1, 3), (mine.ReadCount, mine.ReadTotal));
    }

    [Fact]
    public async Task Role_forward_poll_and_going_again_use_the_live_row()
    {
        using var w = new ChatNikPrivacyWorld();
        await ComeBackAsync(w, removed: true);
        IChatService Svc() => w.T.NewChatService();

        Assert.True((await Svc().ChangeRoleAsync(w.Me.Id, w.Group.Id, w.Ra.Id, ChatMemberRole.Admin, default)).Success);
        Assert.Equal("admin", (await Svc().GetRoomAsync(w.Group.Id, w.Ra.Id, default))!.CurrentUserRole);
        Assert.True((await Svc().ForwardMessageAsync(w.Ra.Id, w.Hello.Id, w.Dm.Id, Guid.NewGuid(), default)).Success);
        Assert.True((await Svc().VotePollAsync(w.Ra.Id, w.LegacyPoll.Id, 1, default)).Success);

        Assert.True((await Svc().RemoveMemberAsync(w.Me.Id, w.Group.Id, w.Ra.Id, default)).Success);
        Assert.Null(await Svc().GetRoomAsync(w.Group.Id, w.Ra.Id, default));   // no old row lets them back in (PR #352)
        Assert.Equal(0, (await Svc().GetMessagesAsync(w.Group.Id, w.Ra.Id, 1, 50, default)).TotalCount);
        var after = await Svc().SendMessageAsync(w.Me.Id, new SendMessageRequest(w.Group.Id, $"{All} {At(w.Ra)}", Guid.NewGuid(), null, "text"), default);
        Assert.True(after.Success, after.Error);
        Assert.DoesNotContain(w.T.Verify().ChatMentions.Where(m => m.MessageId == after.Message!.Id && !m.SuppressNotification), m => m.UserId == w.Ra.Id);
        Assert.False((await Svc().SendMessageAsync(w.Ra.Id, new SendMessageRequest(w.Group.Id, "still here?", Guid.NewGuid(), null, "text"), default)).Success);
    }
}
