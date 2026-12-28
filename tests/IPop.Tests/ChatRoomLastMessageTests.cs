using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Persistence;
using IPop.Application.Chat;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IPop.Tests;

/// C4: the preview is the newest message of each room, found without numbering the room's whole history.
public class ChatRoomLastMessageTests
{
    [Fact]
    public async Task Each_room_previews_its_newest_message_and_a_thread_reply_is_not_one()
    {
        using var t = new TestDb();
        var me = t.AddUser("L1"); var other = t.AddUser("L2");
        var now = DateTime.UtcNow;
        var rooms = Enumerable.Range(0, 3).Select(i => t.AddRoom("group", "Room " + i)).ToList();
        foreach (var r in rooms) { t.AddMember(r.Id, me.Id); t.AddMember(r.Id, other.Id); }
        var parent = t.AddMessage(rooms[0].Id, other.Id, "older", at: now.AddMinutes(-9));
        t.AddMessage(rooms[0].Id, other.Id, "newest of 0", at: now.AddMinutes(-5));
        t.AddMessage(rooms[0].Id, other.Id, "a reply", at: now).ThreadParentId = parent.Id;
        t.AddMessage(rooms[1].Id, other.Id, "newest of 1", at: now.AddDays(-400));   // room 2 stays empty
        await t.Db.SaveChangesAsync();
        var sql = new List<string>();
        using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>(t.Options)
            .LogTo(sql.Add, [Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.CommandExecuted], LogLevel.Information).Options);

        var got = (await new ChatService(db).GetRoomsAsync(me.Id, RoomTab.Groups, 1, 50, default)).Items.ToDictionary(r => r.Name!);

        Assert.EndsWith("newest of 0", got["Room 0"].LastMessage);
        Assert.EndsWith("newest of 1", got["Room 1"].LastMessage);
        Assert.Null(got["Room 2"].LastMessage);
        Assert.NotEmpty(sql);
        Assert.DoesNotContain(sql, s => s.Contains("ROW_NUMBER"));
    }
}
