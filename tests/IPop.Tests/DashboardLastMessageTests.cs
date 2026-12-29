using IPop.Infrastructure.Dashboard;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IPop.Tests;

/// The Recent messages preview is the newest message of each room, found without numbering the room's whole history.
public class DashboardLastMessageTests
{
    private sealed class AllowAll : IPop.Application.Rbac.IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) =>
            Task.FromResult(true);
    }

    [Fact]
    public async Task Each_room_previews_its_newest_message_that_is_not_a_thread_reply_or_system_line()
    {
        using var t = new TestDb();
        var me = t.AddUser("LM_ME"); var other = t.AddUser("LM_B");
        var now = DateTime.UtcNow;
        var rooms = new[] { "Chatty", "Deleted", "Notices", "Empty" }.Select(n => t.AddRoom("group", n)).ToList();
        foreach (var r in rooms) { t.AddMember(r.Id, me.Id); t.AddMember(r.Id, other.Id); }
        var parent = t.AddMessage(rooms[0].Id, other.Id, "older", at: now.AddMinutes(-9));
        t.AddMessage(rooms[0].Id, other.Id, "newest", at: now.AddMinutes(-5));
        t.AddMessage(rooms[0].Id, other.Id, "a reply", at: now.AddMinutes(-4)).ThreadParentId = parent.Id;
        t.AddMessage(rooms[0].Id, other.Id, "someone joined", "system", at: now.AddMinutes(-3));
        t.AddMessage(rooms[1].Id, other.Id, "still here", at: now.AddMinutes(-8));
        var removed = t.AddMessage(rooms[1].Id, other.Id, "taken back", at: now.AddMinutes(-2));
        removed.IsDeleted = true;
        t.AddMessage(rooms[2].Id, other.Id, "group created", "system", at: now.AddMinutes(-1));
        await t.Db.SaveChangesAsync();
        var sql = new List<string>();
        using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>(t.Options)
            .LogTo(sql.Add, [RelationalEventId.CommandExecuted], LogLevel.Information).Options);

        var got = (await new DashboardService(db, permissions: new AllowAll()).GetAsync(me.Id))!.Chats.ToDictionary(c => c.Name);

        Assert.Equal("newest", got["Chatty"].LastMessage);
        Assert.Equal(now.AddMinutes(-5), got["Chatty"].LastMessageAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal("Message deleted", got["Deleted"].LastMessage);
        Assert.Null(got["Notices"].LastMessage);
        Assert.Null(got["Empty"].LastMessage);
        var chatSql = sql.Where(s => s.Contains("\"ChatMessages\"")).ToList();
        Assert.NotEmpty(chatSql);
        Assert.DoesNotContain(chatSql, s => s.Contains("ROW_NUMBER"));
    }
}
