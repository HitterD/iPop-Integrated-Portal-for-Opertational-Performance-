using System.Collections.Concurrent;
using System.Reflection;
using Bunit;
using IPop.Application.Chat;
using IPop.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IPop.Tests;

/// Item 765: the re-read after a drop, against a real SignalR connection. The room list is read once now, so that one read
/// must come after the server has subscribed the connection, or what arrives in between shows nowhere.
public class ChatReconnectTests
{
    private const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;

    /// What the server saw, in order.
    private sealed class Seen { public readonly ConcurrentQueue<string> Order = new(); }

    /// Like ChatHub: rooms are joined in OnConnectedAsync, after the client already counts as connected.
    private sealed class SlowHub(Seen seen) : Hub
    {
        public override async Task OnConnectedAsync() { await Task.Delay(400); seen.Order.Enqueue("subscribed"); }
        public void JoinRoom(Guid roomId) => seen.Order.Enqueue("join " + roomId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Everything_is_read_once_and_only_after_the_hub_has_subscribed(bool roomOpen)
    {
        Guid room = Guid.NewGuid(), other = Guid.NewGuid(), partner = Guid.NewGuid();
        var now = DateTime.UtcNow;
        MessageDto Msg(string text, int minutes) => new(Guid.NewGuid(), room, partner, "Alice", "", "text", text, now.AddMinutes(minutes),
            null, false, null, null, null, null, 0, null, [], [], [], false, Guid.NewGuid());
        MessageDto old = Msg("old", -10), missed = Msg("sent while the hub was down", -1);

        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddSignalR();
        b.Services.AddSingleton<Seen>();
        await using var app = b.Build();
        var seen = app.Services.GetRequiredService<Seen>();
        app.Use((http, next) => { if (http.Request.Path.StartsWithSegments("/api")) seen.Order.Enqueue(http.Request.Path + http.Request.QueryString); return next(http); });
        app.MapHub<SlowHub>("/hubs/chat");
        app.MapGet("/api/chat/rooms", (string tab) => new PagedResult<RoomListDto>(tab == "direct"
            ? [new(other, "dm", null, null, "Budi", "hi", now, 3, false, false, false, "leave", false, true, null, RecipientUserId: partner) { BackOn = "2027-01-04" }]
            : [], tab == "direct" ? 1 : 0, 1, 50));
        app.MapGet("/api/chat/rooms/{id:guid}", (Guid id) => new ChatRoomDto(id, "dm", "Room", null, 2, 0, [new MemberDto(partner, "", "Alice", "member", "busy")], "member", []));
        app.MapGet("/api/chat/rooms/{id:guid}/messages", (Guid id) => new PagedResult<MessageDto>([old, missed], 2, 1, 50));
        await app.StartAsync();

        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        typeof(AuthState).GetField("_accessToken", Priv)!.SetValue(auth, "test");
        var chat = new ChatState(auth, http);
        if (roomOpen)
        {
            typeof(ChatState).GetProperty(nameof(ChatState.ActiveRoomId))!.SetValue(chat, room);
            typeof(ChatState).GetProperty(nameof(ChatState.ActiveMessages))!.SetValue(chat, new List<MessageDto> { old });
        }
        await using var hub = new HubConnectionBuilder().WithUrl(app.Urls.First() + "/hubs/chat").Build();
        typeof(ChatState).GetField("_hub", Priv)!.SetValue(chat, hub);
        await hub.StartAsync();                                                    // connected, not subscribed yet
        await (Task)typeof(ChatState).GetMethod("RefreshOnReconnectAsync", Priv)!.Invoke(chat, null)!;

        var order = seen.Order.ToList();
        Assert.Equal(["subscribed", "join " + (roomOpen ? room : Guid.Empty)], order.Take(2));
        Assert.Equal(2, order.Count(o => o.Contains("/rooms?tab=")));              // direct + groups, once
        var row = Assert.Single(chat.DirectRooms);
        Assert.Equal((3, true, "leave", "2027-01-04"), (row.UnreadCount, row.HasUnreadMention, row.PresenceStatus, row.BackOn));
        if (!roomOpen) return;
        Assert.Equal([old.Id, missed.Id], chat.ActiveMessages.Select(m => m.Id));
        Assert.Equal("busy", Assert.Single(chat.ActiveRoom!.Members).PresenceStatus);
    }
}
