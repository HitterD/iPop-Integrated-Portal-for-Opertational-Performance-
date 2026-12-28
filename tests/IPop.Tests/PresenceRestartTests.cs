using System.Reflection;
using Bunit;
using IPop.Api.Presence;
using IPop.Application.Chat;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static IPop.Tests.LeavePresenceEndpointTests;
using static IPop.Tests.LeavePresenceTests;

namespace IPop.Tests;

/// Item 765 (B1, B2): a presence event costs every open tab work, so it goes out, and renders, only when a status moved.
/// Each test host starts with an empty PresenceBroadcaster: that is the API right after a restart.
public class PresenceRestartTests
{
    private static User Stored(TestDb t, string nik, TimeSpan? seenAgo, bool idle = false, string? manual = null, DateTime? busyUntil = null)
    {
        var u = t.AddUser(nik);
        var row = t.Db.Users.Single(x => x.Id == u.Id);
        row.PresenceLastSeenAt = seenAgo is { } a ? DateTime.UtcNow - a : null;
        row.PresenceIsIdle = idle; row.PresenceManualStatus = manual; row.PresenceBusyUntilUtc = busyUntil;
        t.Db.SaveChanges();
        return u;
    }

    private static List<object?[]> ById(FakeRealtime rt) => rt.Sent.Where(s => s.Evt == RealtimeEvents.PresenceChangedById).Select(s => s.Args).ToList();

    [Fact]
    public async Task After_a_restart_people_whose_status_did_not_change_are_not_announced()
    {
        using var t = new TestDb();
        for (var i = 0; i < 40; i++) Stored(t, $"R{i}", TimeSpan.FromSeconds(50));
        Stored(t, "AWAY", TimeSpan.FromSeconds(50), idle: true);
        Stored(t, "BUSY", TimeSpan.FromSeconds(50), manual: "busy");
        var (app, c, rt) = await StartAsync(t);
        try
        {
            for (var i = 0; i < 40; i++) await Send(c, HttpMethod.Post, "/api/presence/beat", $"R{i}", new { idle = false });
            await Send(c, HttpMethod.Post, "/api/presence/beat", "AWAY", new { idle = true });
            await Send(c, HttpMethod.Post, "/api/presence/beat", "BUSY", new { idle = false });
            Assert.Empty(rt.Sent);
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); c.Dispose(); }
    }

    [Fact]
    public async Task After_a_restart_every_real_change_is_still_announced_once()
    {
        using var t = new TestDb();
        var never = Stored(t, "NEVER", null);
        var gone = Stored(t, "GONE", TimeSpan.FromMinutes(5));
        var back = Stored(t, "BACK", TimeSpan.FromSeconds(50), idle: true);
        var ranOut = Stored(t, "RANOUT", TimeSpan.FromSeconds(50), manual: "busy", busyUntil: DateTime.UtcNow.AddSeconds(-20));
        var same = Stored(t, "SAME", TimeSpan.FromSeconds(50));
        var (app, c, rt) = await StartAsync(t);
        try
        {
            foreach (var nik in new[] { "NEVER", "GONE", "BACK", "RANOUT", "SAME" })
                for (var beat = 0; beat < 2; beat++)
                    await Send(c, HttpMethod.Post, "/api/presence/beat", nik, new { idle = false });
            Assert.Equal(new[] { never.Id, gone.Id, back.Id, ranOut.Id }, ById(rt).Select(a => (Guid)a[0]!));
            Assert.All(ById(rt), a => Assert.Equal("on", a[1]));

            // Known now: the next change goes out as before.
            rt.Sent.Clear();
            await Send(c, HttpMethod.Post, "/api/presence/beat", "SAME", new { idle = true });
            Assert.Equal(new object?[] { same.Id, "away" }, Assert.Single(ById(rt)));
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); c.Dispose(); }
    }

    /// Two tabs beat side by side: the second reads the row after the first wrote it, and must not hide the change.
    [Fact]
    public void The_first_seed_wins()
    {
        var presence = new PresenceBroadcaster(new FakeRealtime());
        presence.Seed("A", "off");
        presence.Seed("A", "on");
        Assert.True(presence.Track("A", "on"));
        Assert.False(presence.Track("A", "on"));
    }

    [Fact]
    public void Chat_renders_only_for_people_it_shows()
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:9") };
        var chat = new ChatState(new AuthState(http, ctx.JSInterop.JSRuntime), http);
        Guid partner = Guid.NewGuid(), member = Guid.NewGuid(), stranger = Guid.NewGuid();
        void Set(string prop, object? v) => typeof(ChatState).GetProperty(prop)!.SetValue(chat, v);
        Set(nameof(ChatState.DirectRooms), new List<RoomListDto> { new(Guid.NewGuid(), "dm", null, "P", "Partner", null, null, 0, false, false, false, "off", false, false, null, RecipientUserId: partner) });
        Set(nameof(ChatState.ActiveRoom), new ChatRoomDto(Guid.NewGuid(), "group", "G", null, 1, 0, [new MemberDto(member, "M", "M", "member", "off")], "owner", []));
        var renders = 0;
        chat.StateChanged += () => renders++;
        void Fire(Guid id, string status) => typeof(ChatState).GetMethod("OnPresenceChanged", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(chat, [id, status]);

        Fire(stranger, "on");
        Fire(partner, "off");
        Assert.Equal(0, renders);
        Fire(partner, "on");
        Assert.Equal((1, "on"), (renders, chat.DirectRooms[0].PresenceStatus));
        Fire(member, "on");
        Assert.Equal((2, 1), (renders, chat.ActiveRoom!.OnlineCount));
    }

    /// The page renders once a minute only while a "Last seen ..." of somebody else can be on screen.
    [Fact]
    public void Last_seen_ticks_only_while_it_shows()
    {
        Guid me = Guid.NewGuid(), other = Guid.NewGuid();
        ChatRoomDto Room(string type, string status, DateTime? seen) => new(Guid.NewGuid(), type, "R", null, 2, 0,
            [new MemberDto(me, "", "Me", "member", "off", DateTime.UtcNow), new MemberDto(other, "", "O", "member", status, seen)], "member", []);
        bool Shows(ChatRoomDto? room, bool panel = false) => IPop.Web.Models.LastSeen.OnScreen(room, me, panel);
        var now = DateTime.UtcNow;
        Assert.True(Shows(Room("dm", "off", now)));
        Assert.False(Shows(Room("dm", "on", now)));
        Assert.False(Shows(Room("dm", "off", null)));      // plain "Offline"
        Assert.False(Shows(Room("group", "off", now)));    // the header only counts who is online
        Assert.True(Shows(Room("group", "off", now), panel: true));
        Assert.False(Shows(null));
    }
}
