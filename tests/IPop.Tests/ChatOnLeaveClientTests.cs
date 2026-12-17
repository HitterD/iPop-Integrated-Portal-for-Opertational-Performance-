using System.Reflection;
using Bunit;
using IPop.Application.Chat;
using IPop.Infrastructure.Calendar;
using IPop.Web.Components.Chat;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static IPop.Tests.ChatLeaveWorld;
using static IPop.Tests.LeavePresenceTests;

namespace IPop.Tests;

/// The client side of "On leave" with the real ChatState and the real AuthState talking HTTP to the real /api/chat endpoints
/// (ChatLeaveWorld): a presenceChanged "leave" updates the room-list dot, the open DM's header pill and thread strip and the member
/// row at once, the server then supplies the back-on day (the event carries none), and a status we do not know never throws.
public class ChatOnLeaveClientTests
{
    private static void Set(object o, string prop, object? v) =>
        o.GetType().GetProperty(prop, BindingFlags.Public | BindingFlags.Instance)!.SetValue(o, v);

    private static void Fire(ChatState chat, string nik, string status) =>
        typeof(ChatState).GetMethod("OnPresenceChanged", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(chat, [nik, status]);

    [Fact]
    public async Task A_presenceChanged_leave_event_updates_dot_pill_strip_and_members_then_the_server_fills_the_back_on_day()
    {
        using var w = new ChatLeaveWorld();
        var (app, _) = await w.StartAsync();
        using var http = new HttpClient(new AsUser("ME-L")) { BaseAddress = new Uri(app.Urls.First()) };
        try
        {
            using var ctx = new BunitContext();
            ctx.JSInterop.Mode = JSRuntimeMode.Loose;
            ctx.Services.AddScoped<PhotoViewerState>();
            var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
            typeof(AuthState).GetField("_accessToken", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(auth, "test");
            var chat = new ChatState(auth, http);
            var budi = w.Budi;

            // Open the DM with Budi (who is online and not on leave yet) the way the page does: from the real endpoints.
            await chat.LoadRoomsAsync();
            var room = (await auth.GetAsync<ChatRoomDto>($"/api/chat/rooms/{w.Dm[budi.Nik].Id}"))!;
            Set(chat, nameof(ChatState.ActiveRoom), room);
            Set(chat, nameof(ChatState.ActiveRoomId), room.Id);
            Assert.Equal(("on", (string?)null), Row(chat, budi.Nik));
            Assert.Empty(ctx.Render<DmLeave>(p => p.Add(c => c.Room, chat.ActiveRoom).Add(c => c.CurrentUserNik, "ME-L").Add(c => c.Strip, true)).Markup.Trim());

            // The calendar saves a Cuti for Budi: the cache is dropped (as every calendar write does) and presenceChanged("BU-L","leave") arrives.
            Leave(w.T, budi.Id, Day(-1), Day(3));
            using (var scope = app.Services.CreateScope()) scope.ServiceProvider.GetRequiredService<ICalendarLeaveService>().Invalidate();
            Fire(chat, budi.Nik, "leave");

            // At once, from the event alone: status "leave" everywhere the person shows, and no invented date.
            Assert.Equal(("leave", (string?)null), Row(chat, budi.Nik));
            var member = chat.ActiveRoom!.Members.Single(m => m.Nik == budi.Nik);
            Assert.Equal(("leave", (string?)null), (member.PresenceStatus, member.BackOn));
            var pill = ctx.Render<DmLeave>(p => p.Add(c => c.Room, chat.ActiveRoom).Add(c => c.CurrentUserNik, "ME-L"));
            Assert.Contains("On leave", pill.Markup);
            Assert.Contains("leave-pill compact", pill.Markup);
            var strip = ctx.Render<DmLeave>(p => p.Add(c => c.Room, chat.ActiveRoom).Add(c => c.CurrentUserNik, "ME-L").Add(c => c.Strip, true));
            Assert.Contains("Budi is on leave", strip.Markup);
            Assert.DoesNotContain("back", strip.Markup);
            var row = ctx.Render<MemberRow>(p => p.Add(c => c.Member, member).Add(c => c.CurrentUserNik, "ME-L").Add(c => c.CurrentUserRole, "member"));
            Assert.Contains("On leave", row.Markup);

            // Then the debounced reload (room list + open room) brings the back-on day from the real server.
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline && (Row(chat, budi.Nik).BackOn is null || chat.ActiveRoom!.Members.Single(m => m.Nik == budi.Nik).BackOn is null))
                await Task.Delay(50);
            var (status, backOn) = Row(chat, budi.Nik);
            Assert.Equal("leave", status);
            var day = LeaveLabel.Day(backOn);
            Assert.NotNull(day);                                                          // e.g. "Mon 21 Dec"
            var strip2 = ctx.Render<DmLeave>(p => p.Add(c => c.Room, chat.ActiveRoom).Add(c => c.CurrentUserNik, "ME-L").Add(c => c.Strip, true));
            Assert.Equal($"Budi is on leave · back {day}. Replies may be slow.", strip2.Find(".lv-strip").TextContent.Trim());

            // The leave ends (midnight sweep sends "on"): status back, the back-on day gone.
            Fire(chat, budi.Nik, "on");
            Assert.Equal(("on", (string?)null), Row(chat, budi.Nik));
            Assert.Null(chat.ActiveRoom!.Members.Single(m => m.Nik == budi.Nik).BackOn);

            // A status this client has never heard of must not throw and must not look like leave.
            Fire(chat, budi.Nik, "teleporting");
            Assert.Equal(("teleporting", (string?)null), Row(chat, budi.Nik));
            Assert.Empty(ctx.Render<DmLeave>(p => p.Add(c => c.Room, chat.ActiveRoom).Add(c => c.CurrentUserNik, "ME-L").Add(c => c.Strip, true)).Markup.Trim());
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); }
    }

    private static (string? Status, string? BackOn) Row(ChatState chat, string nik)
    {
        var r = chat.DirectRooms.Single(r => r.RecipientNik == nik);
        return (r.PresenceStatus, r.BackOn);
    }

    [Theory]
    [InlineData("2026-12-21", "Mon 21 Dec")]
    [InlineData("2027-01-04", "Mon 4 Jan")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("21/12/2026", null)]
    [InlineData("not a date", null)]
    public void Back_on_wording_is_short_english_and_never_throws(string? backOn, string? expected)
    {
        Assert.Equal(expected, LeaveLabel.Day(backOn));
        Assert.Equal(expected is null ? "On leave" : $"On leave · back {expected}", LeaveLabel.Text(backOn));
    }
}
