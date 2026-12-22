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
    [InlineData(true, 1, 0)]   // still muted
    [InlineData(false, 0, 0)]  // unmuted, but already read
    [InlineData(false, 1, 6)]  // unmuted long after the message: a normal unmute, not the race
    public async Task A_muted_message_stays_quiet_unless_the_unmute_was_already_on_its_way(bool stillMuted, int unread, int seconds)
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        var room = MakeRoom(roomId, unread: unread);
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId), Muted(room), false, false, RoomMuted: true), "/mail");

        h.Time.Advance(TimeSpan.FromSeconds(seconds));
        h.Notifs.SyncRoomsSnapshot([stillMuted ? Muted(room) : room]);

        Assert.Empty(h.Notifs.ChatPopups);
        Assert.DoesNotContain(h.Ctx.JSInterop.Invocations, i => i.Identifier.StartsWith("ipopSound.", StringComparison.Ordinal));
    }
}
