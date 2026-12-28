using IPop.Application.Chat;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// Presence and per-user chat state that has to stay live without a page refresh.
public class LivePresenceTests
{
    [Fact]
    public async Task Room_list_reports_idle_dm_partner_as_away()
    {
        using var t = new TestDb();
        var a = t.AddUser("A");
        var b = t.AddUser("B");
        var now = DateTime.UtcNow;
        var roomId = Guid.NewGuid();
        t.Db.ChatRooms.Add(new ChatRoom { Id = roomId, Type = "dm", IsActive = true, CreatedAt = now, LastMessageAt = now });
        t.Db.ChatRoomMembers.AddRange(
            new ChatRoomMember { Id = Guid.NewGuid(), RoomId = roomId, UserId = a.Id, Role = "member", JoinedAt = now },
            new ChatRoomMember { Id = Guid.NewGuid(), RoomId = roomId, UserId = b.Id, Role = "member", JoinedAt = now });
        var partner = t.Db.Users.Single(u => u.Id == b.Id);
        partner.PresenceLastSeenAt = now;
        partner.PresenceIsIdle = true;
        t.Db.SaveChanges();

        var rooms = await new ChatService(t.Verify()).GetRoomsAsync(a.Id, RoomTab.Direct, 1, 20, default);

        Assert.Equal("away", rooms.Items.Single().PresenceStatus);
    }

    private static RoomListDto Dm(string nik, string status) => new(Guid.NewGuid(), "dm", null, nik, $"User {nik}",
        null, null, 0, false, false, false, status, false, false, null, RecipientUserId: ChatTestIds.Of(nik));

    [Fact]
    public void Presence_push_patches_only_the_matching_dm()
    {
        var rooms = new List<RoomListDto> { Dm("A", "off"), Dm("B", "off"), Dm("C", "on") with { Type = "group", RecipientNik = "A", RecipientUserId = ChatTestIds.Of("A") } };

        var patched = ChatState.PatchRoomPresence(rooms, ChatTestIds.Of("A"), "on");

        Assert.Equal("on", patched[0].PresenceStatus);
        Assert.Equal("off", patched[1].PresenceStatus);
        Assert.Equal("on", patched[2].PresenceStatus); // group rows untouched
        Assert.Equal("off", rooms[0].PresenceStatus);   // original list not mutated
    }

    [Fact]
    public void Presence_push_for_unknown_nik_returns_same_list()
    {
        var rooms = new List<RoomListDto> { Dm("A", "off") };
        Assert.Same(rooms, ChatState.PatchRoomPresence(rooms, ChatTestIds.Of("Z"), "on"));
    }

    [Fact]
    public void Presence_push_updates_member_and_recounts_online()
    {
        var room = new ChatRoomDto(Guid.NewGuid(), "group", "G", null, 3, 1,
            [
                new MemberDto(ChatTestIds.Of("A"), "A", "A", "owner", "on"),
                new MemberDto(ChatTestIds.Of("B"), "B", "B", "member", "off"),
                new MemberDto(ChatTestIds.Of("C"), "C", "C", "member", "away"),
            ], "owner", []);

        var up = ChatState.PatchMemberPresence(room, ChatTestIds.Of("B"), "on");
        Assert.Equal("on", up.Members[1].PresenceStatus);
        Assert.Equal(2, up.OnlineCount);

        // away/busy do not count as online (server rule: status == "on").
        var away = ChatState.PatchMemberPresence(up, ChatTestIds.Of("A"), "away");
        Assert.Equal(1, away.OnlineCount);

        Assert.Same(away, ChatState.PatchMemberPresence(away, ChatTestIds.Of("A"), "away"));
    }

    [Fact]
    public void Hub_retry_backoff_widens_then_holds_at_a_minute()
    {
        foreach (var (attempt, seconds) in new[] { (0, 5), (1, 15), (2, 30), (3, 60), (50, 60) })
        {
            Assert.Equal(seconds, HubRetry.Delay(attempt, 0.5).TotalSeconds, 3);
            Assert.Equal(seconds * 0.7, HubRetry.Delay(attempt, 0).TotalSeconds, 3);
            Assert.Equal(seconds * 1.3, HubRetry.Delay(attempt, 1).TotalSeconds, 3);
        }
    }

    /// Item 765: a deploy drops 300 tabs at once; no second may bring back more than a fraction of them.
    [Fact]
    public void Tabs_dropped_together_do_not_come_back_together()
    {
        var tabs = Enumerable.Range(0, 300).Select(i => i / 299.0).ToList();
        int Busiest(Func<double, double> at) => tabs.GroupBy(t => Math.Floor(at(t))).Max(g => g.Count());
        double Auto(double tab, int attempts) => Enumerable.Range(0, attempts).Sum(a => HubRetry.AutoDelay(a, tab)!.Value.TotalSeconds);
        Assert.InRange(Busiest(t => Auto(t, 1)), 1, 45);    // the API is still up (or already back): 1..8 s
        Assert.InRange(Busiest(t => Auto(t, 4)), 1, 15);    // back after about 40 s of downtime
        Assert.All(tabs, t => Assert.InRange(Auto(t, 1), 1, 8));
        Assert.Null(HubRetry.AutoDelay(4, 0.5));
    }

    [Fact]
    public void The_calls_hub_still_tries_at_once()
    {
        Assert.Equal(TimeSpan.Zero, HubRetry.AutoDelay(0, 0.9, atOnce: true));
        Assert.Equal(TimeSpan.Zero, HubRetry.Policy(atOnce: true).NextRetryDelay(new() { PreviousRetryCount = 0 }));
    }

    private sealed class Counting : HttpMessageHandler
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Asked = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Asked.Enqueue(req.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    /// Both hubs drop together. The chat hub reads the room list when it is back, so the app hub coming back first leaves
    /// it alone (it used to read the same two lists a moment earlier); the open room's members are still re-read.
    [Fact]
    public async Task App_hub_back_before_the_chat_hub_leaves_the_room_list_to_it()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.JSInterop.Mode = Bunit.JSRuntimeMode.Loose;
        var asked = new Counting();
        using var http = new HttpClient(asked) { BaseAddress = new Uri("http://localhost/") };
        const System.Reflection.BindingFlags Priv = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        typeof(AuthState).GetField("_accessToken", Priv)!.SetValue(auth, "test");
        var chat = new ChatState(auth, http);
        var room = Guid.NewGuid();
        typeof(ChatState).GetProperty(nameof(ChatState.ActiveRoomId))!.SetValue(chat, room);

        typeof(ChatState).GetMethod("OnAppHubReconnected", Priv)!.Invoke(chat, null);
        await Task.Delay(700);   // past the 300 ms debounce

        Assert.DoesNotContain(asked.Asked, u => u.Contains("/api/chat/rooms?tab="));
        Assert.Contains(asked.Asked, u => u.Contains($"/api/chat/rooms/{room}"));
    }
}
