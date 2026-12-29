using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;
using Xunit.Abstractions;

namespace IPop.Tests;

public class MeetingChatImagesMigrationTests(ITestOutputHelper output)
{
    /// The release must not delete chat of old recorded meetings. Runs the real migration on a throwaway Postgres database;
    /// set IPOP_TEST_PG to a server connection string, without it this test only says it was skipped.
    [Fact]
    public async Task Old_chat_of_recorded_meetings_gets_30_days_from_the_release()
    {
        var server = Environment.GetEnvironmentVariable("IPOP_TEST_PG");
        if (string.IsNullOrWhiteSpace(server)) { output.WriteLine("SKIPPED: IPOP_TEST_PG is not set."); return; }
        await using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>()
            .UseNpgsql($"{server};Database=mchat_{Guid.NewGuid():N}").Options);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261229020636_KeptEditDownloaded");
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "MeetingChatMessages" ("Id","MeetingId","RoomKey","UserId","Kind","Text","SentAt","RecordingId","OffsetSeconds") VALUES
                (gen_random_uuid(), gen_random_uuid(), 'kalosi', gen_random_uuid(), 'text', 'recorded', now() - interval '80 days', gen_random_uuid(), 1),
                (gen_random_uuid(), gen_random_uuid(), 'kalosi', gen_random_uuid(), 'text', 'plain', now(), NULL, NULL);
                """);
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(dir!.FullName, "docs/deploy/meeting-chat-30-days-count.sql"))) dir = dir.Parent;
            await db.Database.OpenConnectionAsync();
            await using (var cmd = db.Database.GetDbConnection().CreateCommand())
            {
                cmd.CommandText = await File.ReadAllTextAsync(Path.Combine(dir.FullName, "docs/deploy/meeting-chat-30-days-count.sql"));
                await using var r = await cmd.ExecuteReaderAsync();
                Assert.True(await r.ReadAsync());
                Assert.Equal((2L, 1L, 1L), (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
            }

            await migrator.MigrateAsync();
            var now = DateTime.UtcNow;
            await IPop.Infrastructure.MeetingRooms.MeetingChatCleanup.RunOnceAsync(db, null, null, null, now, null, default);
            Assert.Equal(["plain", "recorded"], (await db.MeetingChatMessages.Select(m => m.Text).ToListAsync()).Order());
            Assert.Equal(now.AddDays(30), (await db.MeetingChatMessages.SingleAsync(m => m.Text == "recorded")).KeepUntil!.Value, TimeSpan.FromMinutes(2));
            await IPop.Infrastructure.MeetingRooms.MeetingChatCleanup.RunOnceAsync(db, null, null, null, now.AddDays(31), null, default);
            Assert.Empty(await db.MeetingChatMessages.ToListAsync());
            await migrator.MigrateAsync("20261229020636_KeptEditDownloaded");   // and back
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }
}
