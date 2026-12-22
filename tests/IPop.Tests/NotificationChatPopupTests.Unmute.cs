using Bunit;
using IPop.Application.Chat;
using IPop.Web.Components.Notifications;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// A message that lands together with an unmute from another device: the client's room list is
/// still the muted one until chatRoomsChanged has reloaded it.
public partial class NotificationChatPopupTests
{
    private static RoomListDto Muted(RoomListDto room) => room with { IsMuted = true };

    /// The earliest a posted continuation may run: on another thread, finished before the caller moves on.
    /// The browser has one thread; a test host does not.
    private sealed class RunsPostsAtOnce : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            var other = new Thread(() => d(state));
            other.Start();
            other.Join();
        }
    }

    [Fact]
    public async Task Message_racing_an_unmute_from_another_device_pops_up_after_the_room_list_reloads()
    {
        await using var h = await Harness.CreateAsync();
        h.Ctx.Services.AddSingleton(h.Auth);
        h.Ctx.Services.AddSingleton(h.Chat);
        h.Ctx.Services.AddSingleton(h.Notifs);
        h.Ctx.Services.AddSingleton(h.Toasts);
        var roomId = Guid.NewGuid();
        h.Api.GroupRooms.Add(Muted(MakeRoom(roomId, unread: 0)));
        await h.Chat.LoadRoomsAsync();
        var cut = h.Ctx.Render<ChatPopupStack>();
        h.Chat.IncomingMessage += m => h.Notifs.ShowChatMessage(m, "/mail"); // as MainLayout does

        h.Api.GroupRooms[0] = MakeRoom(roomId, unread: 1); // unmuted elsewhere, not reloaded here yet
        await cut.InvokeAsync(() => h.Chat.OnNewMessage(MakeMsg(roomId, content: "Right after unmute")));
        Assert.Empty(h.Notifs.ChatPopups);
        await cut.InvokeAsync(() => h.Chat.LoadRoomsAsync());

        var popup = Assert.Single(h.Notifs.ChatPopups);
        Assert.Equal("Right after unmute", Assert.Single(popup.Messages).Text);
        Assert.Contains(h.Ctx.JSInterop.Invocations, i => i.Identifier == "ipopSound.playFor");
    }

    [Theory]
    [InlineData(true, 0)]   // still muted
    [InlineData(false, 6)]  // unmuted long after the message: a normal unmute, not the race
    public async Task A_muted_message_stays_quiet_unless_the_unmute_was_already_on_its_way(bool stillMuted, int seconds)
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        var room = MakeRoom(roomId);
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId), Muted(room), false, false, RoomMuted: true), "/mail");

        h.Time.Advance(TimeSpan.FromSeconds(seconds));
        h.Notifs.SyncRoomsSnapshot([stillMuted ? Muted(room) : room]);

        Assert.Empty(h.Notifs.ChatPopups);
        Assert.DoesNotContain(h.Ctx.JSInterop.Invocations, i => i.Identifier.StartsWith("ipopSound.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]  // a continuation that overtakes the caller must not lose the card
    public async Task A_reload_sent_before_the_message_was_stored_is_checked_again(bool continuationOvertakes)
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        var room = MakeRoom(roomId, unread: 1);
        h.Api.GroupRooms.Add(room); // what the server answers by now
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId), Muted(room), false, false, RoomMuted: true), "/mail");

        var previous = SynchronizationContext.Current;
        if (continuationOvertakes) SynchronizationContext.SetSynchronizationContext(new RunsPostsAtOnce());
        try { h.Notifs.SyncRoomsSnapshot([room with { UnreadCount = 0 }]); } // the reload that was already in flight
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        await h.Notifs.PendingUnmuteRecheck;

        Assert.Single(h.Notifs.ChatPopups);
    }

    [Fact]
    public async Task An_already_read_muted_message_stays_quiet_after_one_more_look()
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        var room = MakeRoom(roomId, unread: 0);
        h.Api.GroupRooms.Add(room);
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId), Muted(room), false, false, RoomMuted: true), "/mail");

        h.Notifs.SyncRoomsSnapshot([room]);
        await h.Notifs.PendingUnmuteRecheck;
        h.Notifs.SyncRoomsSnapshot([room]);
        await h.Notifs.PendingUnmuteRecheck;

        Assert.Empty(h.Notifs.ChatPopups);
        Assert.DoesNotContain(h.Ctx.JSInterop.Invocations, i => i.Identifier.StartsWith("ipopSound.", StringComparison.Ordinal));
        Assert.Single(h.Api.Requests, r => r.Path.StartsWith("/api/chat/rooms?tab=groups", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]   // an older message is still unread
    [InlineData(false)]  // the deleted one was all there was
    public async Task A_message_deleted_while_held_does_not_keep_its_text_on_the_card(bool olderUnread)
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        var held = MakeMsg(roomId, content: "Wrong chat, sorry");
        var older = MakeMsg(roomId, content: "Still here", createdAt: DateTime.UtcNow.AddMinutes(-1));
        var room = MakeRoom(roomId, unread: olderUnread ? 2 : 1); // the server still counts a deleted message
        h.Api.GroupRooms.Add(room);
        h.Api.RoomMessages[roomId] = [held with { IsDeleted = true, Content = "This message was deleted" }];
        if (olderUnread) h.Api.RoomMessages[roomId].Add(older);
        h.Notifs.ShowChatMessage(new IncomingChatMessage(held, Muted(room), false, false, RoomMuted: true), "/mail");

        h.Notifs.SyncRoomsSnapshot([room]);
        await h.Notifs.PendingChatHydrate;

        if (olderUnread) Assert.Equal("Still here", Assert.Single(Assert.Single(h.Notifs.ChatPopups).Messages).Text);
        else Assert.Empty(h.Notifs.ChatPopups);
    }
}
