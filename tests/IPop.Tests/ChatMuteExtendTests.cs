using Xunit;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using IPop.Application.Chat;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using Microsoft.EntityFrameworkCore;
using static IPop.Tests.ChatNikPrivacyWorld;

namespace IPop.Tests;

/// Snooze (web popup, Notifier) mutes a room for 1 h on every device but must NEVER shorten a longer mute: POST rooms/{id}/mute with
/// extendOnly. Real ChatService on SQLite, real endpoints on a loopback host.
public class ChatMuteExtendTests
{
    private static (Guid Me, Guid Room) Seed(TestDb t)
    {
        var me = t.AddUser("MUT-1"); var other = t.AddUser("MUT-2");
        var room = t.AddRoom("dm"); t.AddMember(room.Id, me.Id); t.AddMember(room.Id, other.Id);
        return (me.Id, room.Id);
    }

    private static Task<MuteResultDto> Mute(TestDb t, Guid me, Guid room, MuteDuration d, bool extendOnly = true)
        => new ChatService(t.Verify()).SetMuteAsync(me, room, d, extendOnly, default);

    private static ChatRoomUserSettings Row(TestDb t, Guid me, Guid room)
        => t.Verify().ChatRoomUserSettings.AsNoTracking().Single(s => s.UserId == me && s.RoomId == room);

    private static void Seed(TestDb t, Guid me, Guid room, bool muted, DateTime? until)
    {
        t.Db.ChatRoomUserSettings.Add(new ChatRoomUserSettings { UserId = me, RoomId = room, IsMuted = muted, MuteExpiresAt = until });
        t.Db.SaveChanges();
    }

    private static void NearlyIn(DateTime? at, TimeSpan span)
    {
        Assert.NotNull(at);
        Assert.InRange((at!.Value - DateTime.UtcNow - span).Duration().TotalSeconds, 0, 60);
    }

    [Fact]
    public async Task Not_muted_and_no_settings_row_is_muted_for_the_asked_time()
    {
        using var t = new TestDb(); var (me, room) = Seed(t);
        var r = await Mute(t, me, room, MuteDuration.OneHour);
        Assert.True(r.Success); Assert.True(r.Applied); Assert.True(r.IsMuted); NearlyIn(r.MuteExpiresAt, TimeSpan.FromHours(1));
        Assert.True(Row(t, me, room).IsMuted);
    }

    [Fact]
    public async Task Settings_row_that_is_not_muted_is_muted_and_keeps_its_other_flags()
    {
        using var t = new TestDb(); var (me, room) = Seed(t);
        t.Db.ChatRoomUserSettings.Add(new ChatRoomUserSettings { UserId = me, RoomId = room, IsPinned = true, PinOrder = 3 }); t.Db.SaveChanges();
        var r = await Mute(t, me, room, MuteDuration.OneHour);
        Assert.True(r.Applied); Assert.True(r.IsMuted);
        var row = Row(t, me, room); Assert.True(row.IsPinned); Assert.Equal(3, row.PinOrder);
    }

    [Fact]
    public async Task A_mute_for_ever_is_never_shortened()
    {
        using var t = new TestDb(); var (me, room) = Seed(t);
        await Mute(t, me, room, MuteDuration.Forever);
        foreach (var d in new[] { MuteDuration.OneHour, MuteDuration.EightHours, MuteDuration.OneWeek, MuteDuration.Forever })
        {
            var r = await Mute(t, me, room, d);
            Assert.False(r.Applied); Assert.True(r.IsMuted); Assert.Null(r.MuteExpiresAt);
        }
        var row = Row(t, me, room); Assert.True(row.IsMuted); Assert.Null(row.MuteExpiresAt);
    }

    [Fact]
    public async Task A_one_week_mute_is_kept_against_one_hour_and_eight_hours_but_not_against_for_ever()
    {
        using var t = new TestDb(); var (me, room) = Seed(t);
        var first = await Mute(t, me, room, MuteDuration.OneWeek);
        foreach (var d in new[] { MuteDuration.OneHour, MuteDuration.EightHours })
        {
            var r = await Mute(t, me, room, d);
            Assert.False(r.Applied); Assert.Equal(first.MuteExpiresAt, r.MuteExpiresAt); Assert.Equal(first.MuteExpiresAt, Row(t, me, room).MuteExpiresAt);
        }
        var forever = await Mute(t, me, room, MuteDuration.Forever);
        Assert.True(forever.Applied); Assert.Null(forever.MuteExpiresAt); Assert.True(forever.IsMuted);
    }

    [Fact]
    public async Task An_eight_hour_mute_is_kept_against_one_hour_and_extended_by_one_week()
    {
        using var t = new TestDb(); var (me, room) = Seed(t);
        var eight = await Mute(t, me, room, MuteDuration.EightHours);
        var hour = await Mute(t, me, room, MuteDuration.OneHour);
        Assert.False(hour.Applied); Assert.Equal(eight.MuteExpiresAt, hour.MuteExpiresAt);
        var week = await Mute(t, me, room, MuteDuration.OneWeek);
        Assert.True(week.Applied); NearlyIn(week.MuteExpiresAt, TimeSpan.FromDays(7));
    }

    [Fact]
    public async Task One_hour_mute_is_extended_by_eight_hours_and_by_for_ever()
    {
        using var t = new TestDb(); var (me, room) = Seed(t);
        await Mute(t, me, room, MuteDuration.OneHour);
        var eight = await Mute(t, me, room, MuteDuration.EightHours);
        Assert.True(eight.Applied); NearlyIn(eight.MuteExpiresAt, TimeSpan.FromHours(8));
        await Mute(t, me, room, MuteDuration.OneHour);
        var forever = await Mute(t, me, room, MuteDuration.Forever);
        Assert.True(forever.Applied); Assert.True(forever.IsMuted); Assert.Null(forever.MuteExpiresAt);
    }

    [Theory]
    [InlineData(MuteDuration.OneHour)]
    [InlineData(MuteDuration.Forever)]
    public async Task An_expired_mute_counts_as_not_muted(MuteDuration d)
    {
        using var t = new TestDb(); var (me, room) = Seed(t);
        Seed(t, me, room, muted: true, until: DateTime.UtcNow.AddMinutes(-5));
        var r = await Mute(t, me, room, d);
        Assert.True(r.Applied); Assert.True(r.IsMuted);
        if (d == MuteDuration.Forever) Assert.Null(r.MuteExpiresAt); else NearlyIn(r.MuteExpiresAt, TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task Without_extendOnly_the_old_overwrite_still_shortens_a_longer_mute()
    {
        using var t = new TestDb(); var (me, room) = Seed(t);
        await Mute(t, me, room, MuteDuration.Forever, extendOnly: false);
        var r = await Mute(t, me, room, MuteDuration.OneHour, extendOnly: false);
        Assert.True(r.Success); Assert.True(r.Applied); Assert.True(r.IsMuted); NearlyIn(r.MuteExpiresAt, TimeSpan.FromHours(1));
        NearlyIn(Row(t, me, room).MuteExpiresAt, TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task Somebody_outside_the_room_cannot_mute_it_and_no_row_is_made()
    {
        using var t = new TestDb(); var (_, room) = Seed(t);
        var stranger = t.AddUser("MUT-X");
        foreach (var ext in new[] { true, false })
        {
            var r = await Mute(t, stranger.Id, room, MuteDuration.OneHour, ext);
            Assert.False(r.Success); Assert.Equal("forbidden", r.Error); Assert.False(r.Applied);
        }
        Assert.False(t.Verify().ChatRoomUserSettings.Any(s => s.UserId == stranger.Id));
    }

    [Fact]
    public async Task Another_users_mute_is_not_touched()
    {
        using var t = new TestDb(); var (me, room) = Seed(t);
        var other = t.Db.ChatRoomMembers.First(m => m.RoomId == room && m.UserId != me).UserId;
        Seed(t, other, room, muted: false, until: null);
        await Mute(t, me, room, MuteDuration.Forever);
        Assert.False(Row(t, other, room).IsMuted);
    }

    /// The race: whichever device writes last, the longer mute stays. Each call is its own context, and the "slow" device loaded the row
    /// BEFORE the other one wrote (the read-then-write bug would put its stale decision back).
    [Theory]
    [InlineData(MuteDuration.OneHour, MuteDuration.EightHours)]
    [InlineData(MuteDuration.OneHour, MuteDuration.OneWeek)]
    [InlineData(MuteDuration.EightHours, MuteDuration.OneWeek)]
    [InlineData(MuteDuration.OneHour, MuteDuration.Forever)]
    [InlineData(MuteDuration.OneWeek, MuteDuration.Forever)]
    public async Task The_longer_mute_wins_in_either_order_even_when_one_device_read_the_row_first(MuteDuration shorter, MuteDuration longer)
    {
        foreach (var longerFirst in new[] { true, false })
        {
            using var t = new TestDb(); var (me, room) = Seed(t);
            Seed(t, me, room, muted: false, until: null);
            var slowCtx = t.Verify();
            var stale = await slowCtx.ChatRoomUserSettings.SingleAsync(s => s.UserId == me && s.RoomId == room); // tracked, IsMuted=false
            var slow = new ChatService(slowCtx);

            // Device B writes while device A (slow) still holds the unmuted row.
            var (first, second) = longerFirst ? (longer, shorter) : (shorter, longer);
            await Mute(t, me, room, first);
            var r = await slow.SetMuteAsync(me, room, second, true, default);

            var row = Row(t, me, room);
            Assert.True(row.IsMuted);
            if (longer == MuteDuration.Forever) Assert.Null(row.MuteExpiresAt);
            else Assert.InRange(row.MuteExpiresAt!.Value - DateTime.UtcNow, TimeSpan.FromHours(longer == MuteDuration.EightHours ? 7.9 : 24 * 6.9), TimeSpan.FromDays(8));
            Assert.Equal(row.MuteExpiresAt, r.MuteExpiresAt); // the answer to the slow device is the state that really holds
            Assert.Equal(!longerFirst, r.Applied);
            _ = stale;
        }
    }

    /// Many snoozes at once on separate connections to one database file: the result is always the longest asked.
    [Fact]
    public async Task Snoozes_fired_at_the_same_moment_end_with_the_longest()
    {
        var file = Path.Combine(Path.GetTempPath(), $"ipop-mute-{Guid.NewGuid():N}.db");
        try
        {
            var opts = new DbContextOptionsBuilder<IPop.Infrastructure.Persistence.IPopDbContext>()
                .UseSqlite($"Data Source={file};Pooling=False;Default Timeout=30").Options;
            Guid me, room;
            using (var setup = new IPop.Infrastructure.Persistence.IPopDbContext(opts))
            {
                await setup.Database.EnsureCreatedAsync();
                var u1 = new User { Id = Guid.NewGuid(), Nik = "RACE-1", Name = "R1", Email = "r1@t.co", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
                var rm = new ChatRoom { Id = Guid.NewGuid(), Type = "group", Name = "g", IsActive = true, CreatedAt = DateTime.UtcNow, LastMessageAt = DateTime.UtcNow };
                setup.Users.Add(u1); setup.ChatRooms.Add(rm);
                setup.ChatRoomMembers.Add(new ChatRoomMember { RoomId = rm.Id, UserId = u1.Id, Role = "member", JoinedAt = DateTime.UtcNow });
                await setup.SaveChangesAsync();
                me = u1.Id; room = rm.Id;
            }
            var asked = new[] { MuteDuration.OneHour, MuteDuration.EightHours, MuteDuration.OneHour, MuteDuration.OneWeek, MuteDuration.OneHour, MuteDuration.EightHours };
            await Task.WhenAll(asked.Select(async d =>
            {
                await using var ctx = new IPop.Infrastructure.Persistence.IPopDbContext(opts);
                return await new ChatService(ctx).SetMuteAsync(me, room, d, true, default);
            }));
            using var check = new IPop.Infrastructure.Persistence.IPopDbContext(opts);
            var row = check.ChatRoomUserSettings.AsNoTracking().Single(s => s.UserId == me && s.RoomId == room);
            Assert.True(row.IsMuted);
            Assert.InRange(row.MuteExpiresAt!.Value - DateTime.UtcNow, TimeSpan.FromDays(6.9), TimeSpan.FromDays(7.1));
        }
        finally { foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(file) + "*")) try { File.Delete(f); } catch { } }
    }

    /// Opening the room list clears mutes that ran out. That used to read them and save IsMuted=false later, so a snooze that landed
    /// in between was wiped (answer applied:true, room not muted). The snooze is fired by a command interceptor right before the
    /// clean-up's UPDATE reaches the database, i.e. exactly in the gap, from another connection.
    [Fact]
    public async Task A_snooze_landing_in_the_gap_of_the_expired_mute_cleanup_survives()
    {
        var file = Path.Combine(Path.GetTempPath(), $"ipop-mute-gap-{Guid.NewGuid():N}.db");
        try
        {
            var plain = new DbContextOptionsBuilder<IPop.Infrastructure.Persistence.IPopDbContext>()
                .UseSqlite($"Data Source={file};Pooling=False;Default Timeout=30").Options;
            Guid me, room;
            using (var setup = new IPop.Infrastructure.Persistence.IPopDbContext(plain))
            {
                await setup.Database.EnsureCreatedAsync();
                var u = new User { Id = Guid.NewGuid(), Nik = "GAP-1", Name = "G1", Email = "g1@t.co", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
                var rm = new ChatRoom { Id = Guid.NewGuid(), Type = "group", Name = "g", IsActive = true, CreatedAt = DateTime.UtcNow, LastMessageAt = DateTime.UtcNow };
                setup.Users.Add(u); setup.ChatRooms.Add(rm);
                setup.ChatRoomMembers.Add(new ChatRoomMember { RoomId = rm.Id, UserId = u.Id, Role = "member", JoinedAt = DateTime.UtcNow });
                setup.ChatRoomUserSettings.Add(new ChatRoomUserSettings { UserId = u.Id, RoomId = rm.Id, IsMuted = true, MuteExpiresAt = DateTime.UtcNow.AddMinutes(-5) });
                await setup.SaveChangesAsync();
                me = u.Id; room = rm.Id;
            }

            var gap = new SnoozeInTheGap(async () =>
            {
                await using var other = new IPop.Infrastructure.Persistence.IPopDbContext(plain);
                var r = await new ChatService(other).SetMuteAsync(me, room, MuteDuration.OneHour, true, default);
                Assert.True(r.Applied); // the old mute had ended, so this snooze really is accepted
            });
            var withGap = new DbContextOptionsBuilder<IPop.Infrastructure.Persistence.IPopDbContext>()
                .UseSqlite($"Data Source={file};Pooling=False;Default Timeout=30").AddInterceptors(gap).Options;
            await using (var ctx = new IPop.Infrastructure.Persistence.IPopDbContext(withGap))
                await new ChatService(ctx).GetRoomsAsync(me, RoomTab.Groups, 1, 20, default);

            Assert.True(gap.Fired, "the snooze was never fired into the gap: the test would prove nothing");
            using var check = new IPop.Infrastructure.Persistence.IPopDbContext(plain);
            var row = check.ChatRoomUserSettings.AsNoTracking().Single(s => s.UserId == me && s.RoomId == room);
            Assert.True(row.IsMuted, "the clean-up wiped the snooze that arrived after it read the expired mute");
            NearlyIn(row.MuteExpiresAt, TimeSpan.FromHours(1));
        }
        finally { foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(file) + "*")) try { File.Delete(f); } catch { } }
    }

    /// Runs `snooze` once, just before the first UPDATE of ChatRoomUserSettings is sent (the clean-up's write).
    private sealed class SnoozeInTheGap(Func<Task> snooze) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public bool Fired { get; private set; }
        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken ct = default)
        { await MaybeFire(command); return result; }

        // SaveChanges sends its UPDATE as a reader (it reads the affected-row count back).
        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken ct = default)
        { await MaybeFire(command); return result; }

        private async Task MaybeFire(System.Data.Common.DbCommand command)
        {
            if (!Fired && command.CommandText.TrimStart().StartsWith("UPDATE \"ChatRoomUserSettings\"", StringComparison.OrdinalIgnoreCase))
            {
                Fired = true;
                await snooze();
            }
        }
    }

    // ── The real endpoint ──

    private static async Task<(HttpStatusCode Code, JsonElement Json, string Raw)> Post(HttpClient c, string nik, Guid room, object body)
    {
        var res = await c.SendAsync(Req(HttpMethod.Post, $"/api/chat/rooms/{room}/mute", nik, body: body));
        var raw = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, JsonDocument.Parse(raw).RootElement.Clone(), raw);
    }

    [Fact]
    public async Task Endpoint_answers_the_state_tells_other_devices_only_when_it_changed_and_never_shortens()
    {
        using var w = new ChatNikPrivacyWorld();
        var (app, c) = await w.StartAsync();
        try
        {
            // Week first (no extendOnly = the old call a client sends today), then a 1 h snooze with extendOnly.
            var week = await Post(c, MeNik, w.Dm.Id, new { duration = "1w" });
            Assert.Equal(HttpStatusCode.OK, week.Code);
            Assert.True(week.Json.GetProperty("success").GetBoolean()); Assert.True(week.Json.GetProperty("isMuted").GetBoolean()); Assert.True(week.Json.GetProperty("applied").GetBoolean());
            var weekEnds = week.Json.GetProperty("muteExpiresAt").GetDateTime();
            Assert.Equal(1, w.UserEvents.Count(e => e.Evt == "chatRoomsChanged" && e.Nik == MeNik));

            var snooze = await Post(c, MeNik, w.Dm.Id, new { duration = "1h", extendOnly = true });
            Assert.Equal(HttpStatusCode.OK, snooze.Code);
            Assert.False(snooze.Json.GetProperty("applied").GetBoolean());
            Assert.True(snooze.Json.GetProperty("isMuted").GetBoolean());
            Assert.Equal(weekEnds, snooze.Json.GetProperty("muteExpiresAt").GetDateTime());
            Assert.Equal(1, w.UserEvents.Count(e => e.Evt == "chatRoomsChanged"));   // nothing changed, nobody told

            // Old behaviour untouched: without extendOnly the 1 h overwrite shortens and tells the other devices.
            var over = await Post(c, MeNik, w.Dm.Id, new { duration = "1h" });
            Assert.True(over.Json.GetProperty("applied").GetBoolean());
            Assert.True(over.Json.GetProperty("muteExpiresAt").GetDateTime() < weekEnds);
            Assert.Equal(2, w.UserEvents.Count(e => e.Evt == "chatRoomsChanged"));

            // For ever = isMuted true with a null end; extendOnly 1 h keeps it.
            var forever = await Post(c, MeNik, w.Dm.Id, new { duration = "forever", extendOnly = true });
            Assert.True(forever.Json.GetProperty("applied").GetBoolean());
            Assert.True(forever.Json.GetProperty("isMuted").GetBoolean());
            Assert.Equal(JsonValueKind.Null, forever.Json.GetProperty("muteExpiresAt").ValueKind);
            var keep = await Post(c, MeNik, w.Dm.Id, new { duration = "1h", extendOnly = true });
            Assert.False(keep.Json.GetProperty("applied").GetBoolean());
            Assert.True(keep.Json.GetProperty("isMuted").GetBoolean());
            Assert.Equal(JsonValueKind.Null, keep.Json.GetProperty("muteExpiresAt").ValueKind);

            // Unmute removes even a mute for ever; then a snooze mutes again.
            var del = await c.SendAsync(Req(HttpMethod.Delete, $"/api/chat/rooms/{w.Dm.Id}/mute", MeNik));
            Assert.Equal(HttpStatusCode.OK, del.StatusCode);
            var again = await Post(c, MeNik, w.Dm.Id, new { duration = "1h", extendOnly = true });
            Assert.True(again.Json.GetProperty("applied").GetBoolean()); Assert.True(again.Json.GetProperty("isMuted").GetBoolean());

            foreach (var raw in new[] { week.Raw, snooze.Raw, forever.Raw, keep.Raw, again.Raw })
                foreach (var nik in Others) Assert.DoesNotContain(nik, raw);
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task Endpoint_keeps_its_errors_for_extendOnly_too()
    {
        using var w = new ChatNikPrivacyWorld();
        var (app, c) = await w.StartAsync();
        try
        {
            var bad = await Post(c, MeNik, w.Dm.Id, new { duration = "2d", extendOnly = true });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.Code);
            Assert.Equal("invalid_duration", bad.Json.GetProperty("code").GetString());

            var notMember = await Post(c, BuNik, w.Dm.Id, new { duration = "1h", extendOnly = true });   // Budi is not in Maya's DM
            Assert.Equal(HttpStatusCode.Forbidden, notMember.Code);
            Assert.Equal("forbidden", notMember.Json.GetProperty("code").GetString());

            var anon = await c.PostAsJsonAsync($"/api/chat/rooms/{w.Dm.Id}/mute", new { duration = "1h", extendOnly = true });
            Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }
}
