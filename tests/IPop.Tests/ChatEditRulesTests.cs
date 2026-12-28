using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using Xunit;

namespace IPop.Tests;

/// What an edit may change: typed text and the caption of a photo/file (BIGIS 537, decisions 15 and 22).
public class ChatEditRulesTests
{
    [Fact]
    public async Task A_caption_can_be_emptied()
    {
        using var t = new TestDb();
        var (userId, messageId) = Seed(t, "floor plan", "image/png");

        var r = await new ChatService(t.Verify()).EditMessageAsync(userId, messageId, "  ", default);

        Assert.True(r.Success, r.Error);
        Assert.Equal("", t.Verify().ChatMessages.Single(x => x.Id == messageId).Content);
        Assert.NotNull(r.Message!.EditedAt);
    }

    [Fact]
    public async Task An_emptied_caption_can_be_typed_again()
    {
        using var t = new TestDb();
        var (userId, messageId) = Seed(t, "floor plan", "image/png");
        var emptied = await new ChatService(t.Verify()).EditMessageAsync(userId, messageId, "", default);
        Assert.True(emptied.Success, emptied.Error);

        var r = await new ChatService(t.Verify()).EditMessageAsync(userId, messageId, "floor plan v2", default);

        Assert.True(r.Success, r.Error);
        Assert.Equal("floor plan v2", t.Verify().ChatMessages.Single(x => x.Id == messageId).Content);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task A_text_message_still_needs_text(string? empty)
    {
        using var t = new TestDb();
        var (userId, messageId) = Seed(t, "hello", mime: null);

        var r = await new ChatService(t.Verify()).EditMessageAsync(userId, messageId, empty!, default);

        Assert.False(r.Success);
        Assert.Equal("content_required", r.Error);
        Assert.Equal("hello", t.Verify().ChatMessages.Single(x => x.Id == messageId).Content);
    }

    [Theory]
    [InlineData("(voice)", "audio/webm")]        // voice note
    [InlineData("", "application/pdf")]          // a file sent without a caption
    [InlineData("(attachment)", "image/png")]    // the same, legacy placeholder
    public async Task Voice_notes_and_bare_files_are_not_editable(string content, string mime)
    {
        using var t = new TestDb();
        var (userId, messageId) = Seed(t, content, mime);

        var r = await new ChatService(t.Verify()).EditMessageAsync(userId, messageId, "added later", default);

        Assert.False(r.Success);
        Assert.Equal("not_editable", r.Error);
        Assert.Equal(content, t.Verify().ChatMessages.Single(x => x.Id == messageId).Content);
    }

    [Fact]
    public async Task A_member_who_left_cannot_empty_their_caption()
    {
        using var t = new TestDb();
        var (userId, messageId) = Seed(t, "floor plan", "image/png");
        t.Db.ChatRoomMembers.Single(m => m.UserId == userId).LeftAt = DateTime.UtcNow.AddMinutes(-1);
        t.Db.SaveChanges();

        var r = await new ChatService(t.Verify()).EditMessageAsync(userId, messageId, "", default);

        Assert.False(r.Success);
        Assert.Equal("forbidden", r.Error);
    }

    private static (Guid UserId, Guid MessageId) Seed(TestDb t, string content, string? mime)
    {
        var a = t.AddUser("ER1"); var b = t.AddUser("ER2");
        var room = t.AddRoom("group", "R");
        t.AddMember(room.Id, a.Id, "owner"); t.AddMember(room.Id, b.Id);
        var m = t.AddMessage(room.Id, a.Id, content);
        if (mime is not null)
        {
            t.Db.ChatAttachments.Add(new ChatAttachment
            {
                Id = Guid.NewGuid(), MessageId = m.Id, FileName = "file", FileSize = 10,
                MimeType = mime, SynologyServer = "test", SynologyPath = $"chat/{room.Id}/file", CreatedAt = DateTime.UtcNow,
            });
            t.Db.SaveChanges();
        }
        return (a.Id, m.Id);
    }
}
