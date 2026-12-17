using System.Text.Json;
using IPop.Application.Chat;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Chat;
using Xunit;
using static IPop.Tests.ChatLeaveWorld;
using static IPop.Tests.LeavePresenceTests;

namespace IPop.Tests;

/// Presence "leave" in Chat (item 232) through the REAL /api/chat endpoints, the real ChatService and the real
/// CalendarLeaveLookup on a loopback host over SQLite (see ChatLeaveWorld): no status string and no key is mocked.
public class ChatOnLeaveTests : IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly ChatLeaveWorld w = new();
    private TestDb t => w.T;
    private User me => w.Me; private User rina => w.Rina; private User budi => w.Budi; private User hidden => w.Hidden; private User priv => w.Priv; private User wfh => w.Wfh;
    private ChatRoom group => w.Group;

    public void Dispose() => w.Dispose();

    private Task<(Microsoft.AspNetCore.Builder.WebApplication App, HttpClient Client)> StartAsync() => w.StartAsync();
    private User P(string nik, string name) => w.P(nik, name);

    private sealed class CountingLeave(ICalendarLeaveService inner) : ICalendarLeaveService
    {
        public int Everyone;
        public Task<LeaveStatus> GetAsync(Guid userId, CancellationToken ct) => inner.GetAsync(userId, ct);
        public Task<IReadOnlyDictionary<Guid, LeaveStatus>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) => inner.GetManyAsync(ids, ct);
        public Task<IReadOnlyDictionary<Guid, LeaveStatus>> GetEveryoneOnLeaveAsync(CancellationToken ct) { Interlocked.Increment(ref Everyone); return inner.GetEveryoneOnLeaveAsync(ct); }
        public void Invalidate() => inner.Invalidate();
    }

    private static async Task<JsonElement> Get(HttpClient c, string path, string nik)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Add("X-Test-Nik", nik);
        var res = await c.SendAsync(req);
        var body = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, $"{path} -> {(int)res.StatusCode} {body}");
        return JsonSerializer.Deserialize<JsonElement>(body, Web);
    }

    private static (string? Status, string? BackOn) StatusOf(JsonElement e, string statusProp = "presenceStatus") =>
        (e.GetProperty(statusProp).GetString(), e.TryGetProperty("backOn", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null);

    private static void AssertBackOnIsAFutureDay(string? backOn)
    {
        Assert.NotNull(backOn);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}$", backOn);
        Assert.True(DateOnly.ParseExact(backOn, "yyyy-MM-dd") >= DateOnly.FromDateTime(Day(3)));
    }

    [Fact]
    public async Task Room_list_shows_leave_and_back_on_only_for_a_person_whose_leave_may_be_shown()
    {
        var (app, c) = await StartAsync();
        try
        {
            var list = await Get(c, "/api/chat/rooms?tab=direct&pageSize=100", "ME-L");
            var byName = list.GetProperty("items").EnumerateArray().ToDictionary(r => r.GetProperty("recipientName").GetString()!);
            var rinaRow = StatusOf(byName["Rina Leave"]);
            Assert.Equal("leave", rinaRow.Status);
            AssertBackOnIsAFutureDay(rinaRow.BackOn);
            foreach (var other in new[] { "Budi Plain", "Hana Hidden", "Pia Private", "Wulan Wfh" })
                Assert.Equal(("on", (string?)null), StatusOf(byName[other]));        // online, no leave, no back-on day
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task Open_room_members_carry_leave_and_the_online_count_ignores_it()
    {
        var (app, c) = await StartAsync();
        try
        {
            var room = await Get(c, $"/api/chat/rooms/{group.Id}", "ME-L");
            var members = room.GetProperty("members").EnumerateArray().ToDictionary(m => m.GetProperty("name").GetString()!);
            Assert.Equal("leave", members["Rina Leave"].GetProperty("presenceStatus").GetString());
            AssertBackOnIsAFutureDay(members["Rina Leave"].GetProperty("backOn").GetString());
            Assert.Equal("on", members["Budi Plain"].GetProperty("presenceStatus").GetString());
            Assert.Equal(JsonValueKind.Null, members["Budi Plain"].GetProperty("backOn").ValueKind);
            Assert.Equal(2, room.GetProperty("onlineCount").GetInt32());              // me + Budi; Rina is on leave, not online
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task People_and_user_lookup_agree_and_stay_free_of_nik_for_an_ordinary_user()
    {
        var lena = P("LE-L", "Lena Leave");    // on leave, no DM with me yet: she is listed under People
        Leave(t, lena.Id, Day(-2), Day(3));
        P("OT-L", "Lena Other");
        var (app, c) = await StartAsync();
        try
        {
            var people = await Get(c, "/api/chat/people?q=lena", "ME-L");
            var rows = people.GetProperty("items").EnumerateArray().ToDictionary(p => p.GetProperty("name").GetString()!);
            Assert.Equal("leave", rows["Lena Leave"].GetProperty("presenceStatus").GetString());
            AssertBackOnIsAFutureDay(rows["Lena Leave"].GetProperty("backOn").GetString());
            Assert.Equal("on", rows["Lena Other"].GetProperty("presenceStatus").GetString());
            Assert.Equal(JsonValueKind.Null, rows["Lena Other"].GetProperty("backOn").ValueKind);
            Assert.All(rows.Values, p => Assert.Equal(JsonValueKind.Null, p.GetProperty("nik").ValueKind));

            var one = await Get(c, $"/api/chat/users/{lena.Id}", "ME-L");
            Assert.Equal("leave", one.GetProperty("status").GetString());
            AssertBackOnIsAFutureDay(one.GetProperty("backOn").GetString());
            var plain = await Get(c, $"/api/chat/users/{budi.Id}", "ME-L");
            Assert.Equal(("on", JsonValueKind.Null), (plain.GetProperty("status").GetString(), plain.GetProperty("backOn").ValueKind));
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task A_room_list_and_a_member_list_read_the_leave_roster_once_each_not_once_per_person()
    {
        var counting = new CountingLeave(new CalendarLeaveLookup(t.Verify(), new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())));
        var svc = new ChatService(t.Verify(), null, counting);
        var rooms = await svc.GetRoomsAsync(me.Id, RoomTab.Direct, 1, 100, default);
        Assert.Equal(5, rooms.Items.Count);
        Assert.Equal(1, counting.Everyone);                                           // 5 partners, one roster read
        var room = await svc.GetRoomAsync(group.Id, me.Id, default);
        Assert.Equal(2, counting.Everyone);
        Assert.Equal("leave", room!.Members.Single(m => m.Name == "Rina Leave").PresenceStatus);
    }

    // /api/chat/rooms/search and /api/chat/users/directory filter with EF.Functions.ILike, which exists only on Npgsql (the same
    // boundary as ChatServiceTests / ChatSearchSeenPrivacyTests), so SQLite cannot run them. Both go through ChatLeave.Overlay /
    // LeavePresence.For with the real roster, which is what this pins, next to the real endpoints above.
    [Fact]
    public async Task Overlay_with_the_real_roster_never_leaks_hidden_private_or_non_leave_types()
    {
        var roster = await new CalendarLeaveLookup(t.Verify(), new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()))
            .GetEveryoneOnLeaveAsync(default);
        Assert.Equal(("leave", true), (ChatLeave.Overlay("busy", rina.Id, roster).Status, ChatLeave.Overlay("off", rina.Id, roster).BackOn is not null));
        foreach (var u in new[] { budi, hidden, priv, wfh, me })
            Assert.Equal(("on", (string?)null), ChatLeave.Overlay("on", u.Id, roster));
        Assert.Equal((null, (string?)null), ChatLeave.Overlay(null, budi.Id, roster));      // a group room has no status: stays empty
        Assert.Equal("2026-12-21", ChatLeave.Day(new DateOnly(2026, 12, 21)));
        Assert.Null(ChatLeave.Day(null));
    }
}
