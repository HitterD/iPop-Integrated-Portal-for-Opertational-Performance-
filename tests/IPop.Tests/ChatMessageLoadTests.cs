using System.Data.Common;
using IPop.Application.Chat;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace IPop.Tests;

/// C6: a page of messages reads what it shows. One message with 2 files, 10 reactions and 30 readers used to be 600 rows.
/// The two searches load the same way (WithRowData) but need Postgres for ILIKE, so they are not run here.
public class ChatMessageLoadTests
{
    /// Every query as sent. Rows are counted by running it again: EF's own ReadCount leaves split queries out.
    private sealed class Sent : DbCommandInterceptor
    {
        private readonly List<(string Sql, List<(string Name, object? Value)> Args)> _all = [];
        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand c, CommandExecutedEventData d, DbDataReader r, CancellationToken ct = default)
        { _all.Add((c.CommandText, c.Parameters.Cast<DbParameter>().Select(p => (p.ParameterName, p.Value)).ToList())); return new(r); }

        public int Rows(DbConnection db)
        {
            var rows = 0;
            foreach (var (sql, args) in _all)
            {
                using var c = db.CreateCommand();
                c.CommandText = sql;
                foreach (var (name, value) in args) { var p = c.CreateParameter(); p.ParameterName = name; p.Value = value; c.Parameters.Add(p); }
                using var r = c.ExecuteReader();
                while (r.Read()) rows++;
            }
            return rows;
        }
    }

    [Theory]
    [InlineData("history")]
    [InlineData("mentions")]
    [InlineData("thread")]
    public async Task Files_reactions_and_readers_are_not_multiplied_and_the_message_is_complete(string how)
    {
        using var t = new TestDb();
        var me = t.AddUser("M1"); var writer = t.AddUser("M2");
        var room = t.AddRoom("group", "G");
        t.AddMember(room.Id, me.Id); t.AddMember(room.Id, writer.Id);
        var now = DateTime.UtcNow;
        var parent = t.AddMessage(room.Id, writer.Id, "parent", at: now.AddHours(-2));
        var theirs = t.AddMessage(room.Id, writer.Id, "needle theirs", at: now.AddMinutes(-2));
        var mine = t.AddMessage(room.Id, me.Id, "needle mine", at: now.AddMinutes(-1));
        if (how == "thread") theirs.ThreadParentId = mine.ThreadParentId = parent.Id;
        t.Db.ChatMentions.Add(new ChatMention { Id = Guid.NewGuid(), MessageId = theirs.Id, UserId = me.Id, CreatedAt = now });
        foreach (var m in new[] { theirs, mine })
        {
            for (var i = 0; i < 2; i++)
                t.Db.ChatAttachments.Add(new ChatAttachment { Id = Guid.NewGuid(), MessageId = m.Id, FileName = i + ".png", FileSize = 1, MimeType = "image/png", SynologyServer = "local", SynologyPath = "x", CreatedAt = now.AddSeconds(i) });
        }
        for (var i = 0; i < 30; i++)
        {
            var reader = t.AddUser("R" + i);
            if (i < 10) t.AddMember(room.Id, reader.Id);
            foreach (var m in new[] { theirs, mine })
            {
                if (i < 10) t.Db.ChatReactions.Add(new ChatReaction { MessageId = m.Id, UserId = reader.Id, Emoji = "👍", CreatedAt = now });
                t.Db.ChatReadReceipts.Add(new ChatReadReceipt { MessageId = m.Id, UserId = reader.Id, DeliveredAt = now, ReadAt = now });
            }
        }
        await t.Db.SaveChangesAsync();
        var sent = new Sent();
        using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>(t.Options).AddInterceptors(sent).Options);
        var svc = new ChatService(db);

        var page = how switch
        {
            "history" => await svc.GetMessagesAsync(room.Id, me.Id, 1, 50, default),
            "mentions" => await svc.GetUnreadMentionsAsync(me.Id, 1, 50, default),
            _ => await svc.GetThreadRepliesAsync(parent.Id, me.Id, 1, 50, default),
        };

        var got = page.Items.ToDictionary(m => m.Id);
        foreach (var id in how == "mentions" ? [theirs.Id] : new[] { theirs.Id, mine.Id })
        {
            Assert.Equal(2, got[id].Attachments.Count);
            Assert.Equal(10, Assert.Single(got[id].Reactions).Count);
        }
        Assert.Null(got[theirs.Id].DeliveryStatus);
        if (how != "mentions") Assert.NotNull(got[mine.Id].DeliveryStatus);
        if (how == "history") Assert.Equal((10, 11, "delivered"), (got[mine.Id].ReadCount, got[mine.Id].ReadTotal, got[mine.Id].DeliveryStatus));
        else if (how != "mentions") Assert.Equal("read", got[mine.Id].DeliveryStatus);
        // 2 messages with 4 files, 20 reactions and the 30 readers of mine only (theirs would be 30 more), and a few single rows.
        var rows = sent.Rows(db.Database.GetDbConnection());
        Assert.True(rows <= (how == "mentions" ? 35 : how == "thread" ? 65 : 80), $"{rows} rows");
    }
}
