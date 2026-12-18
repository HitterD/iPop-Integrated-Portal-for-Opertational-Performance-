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

    private static void Fire(ChatState chat, Guid userId, string status) =>
        typeof(ChatState).GetMethod("OnPresenceChanged", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(chat, [userId, status]);

    [Fact]
    public async Task A_presenceChanged_leave_event_updates_dot_pill_strip_and_members_then_the_server_fills_the_back_on_day()
    {
        using var w = new ChatLeaveWorld();
        var (app, _) = await w.StartAsync();
        var gate = new HoldableUser("ME-L");
        using var http = new HttpClient(gate) { BaseAddress = new Uri(app.Urls.First()) };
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
            Assert.Equal(("on", (string?)null), Row(chat, budi.Id));
            Assert.Empty(ctx.Render<DmLeave>(p => p.Add(c => c.Room, chat.ActiveRoom).Add(c => c.CurrentUserId, w.Me.Id).Add(c => c.Strip, true)).Markup.Trim());

            // The calendar saves a Cuti for Budi: the cache is dropped (as every calendar write does) and presenceChanged("BU-L","leave") arrives.
            // The server's answers are held back until released, so "from the event alone" below is a fact and not a race against the reload.
            gate.Hold();
            Leave(w.T, budi.Id, Day(-1), Day(3));
            using (var scope = app.Services.CreateScope()) scope.ServiceProvider.GetRequiredService<ICalendarLeaveService>().Invalidate();
            Fire(chat, budi.Id, "leave");

            // At once, from the event alone: status "leave" everywhere the person shows, and no invented date.
            Assert.Equal(("leave", (string?)null), Row(chat, budi.Id));
            var member = chat.ActiveRoom!.Members.Single(m => m.UserId == budi.Id);
            Assert.Equal(("leave", (string?)null), (member.PresenceStatus, member.BackOn));
            var pill = ctx.Render<DmLeave>(p => p.Add(c => c.Room, chat.ActiveRoom).Add(c => c.CurrentUserId, w.Me.Id));
            Assert.Contains("On leave", pill.Markup);
            Assert.Contains("leave-pill compact", pill.Markup);
            var strip = ctx.Render<DmLeave>(p => p.Add(c => c.Room, chat.ActiveRoom).Add(c => c.CurrentUserId, w.Me.Id).Add(c => c.Strip, true));
            Assert.Contains("Budi is on leave", strip.Markup);
            Assert.DoesNotContain("back", strip.Markup);
            var row = ctx.Render<MemberRow>(p => p.Add(c => c.Member, member).Add(c => c.CurrentUserId, w.Me.Id).Add(c => c.CurrentUserRole, "member"));
            Assert.Contains("On leave", row.Markup);

            gate.Release();

            // Then the debounced reload (room list + open room) brings the back-on day from the real server. Wait for that
            // CONDITION, not for a stretch of time: on a busy machine the 300 ms debounce and two HTTP round trips can take far longer.
            await Until(() => Row(chat, budi.Id).BackOn is not null && chat.ActiveRoom!.Members.Single(m => m.UserId == budi.Id).BackOn is not null,
                "the back-on day to reach the room list and the open room");
            var (status, backOn) = Row(chat, budi.Id);
            Assert.Equal("leave", status);
            var day = LeaveLabel.Day(backOn);
            Assert.NotNull(day);                                                          // e.g. "Mon 21 Dec"
            var strip2 = ctx.Render<DmLeave>(p => p.Add(c => c.Room, chat.ActiveRoom).Add(c => c.CurrentUserId, w.Me.Id).Add(c => c.Strip, true));
            Assert.Equal($"Budi is on leave · back {day}. Replies may be slow.", strip2.Find(".lv-strip").TextContent.Trim());

            // The leave ends (midnight sweep sends "on"): status back, the back-on day gone.
            Fire(chat, budi.Id, "on");
            Assert.Equal(("on", (string?)null), Row(chat, budi.Id));
            Assert.Null(chat.ActiveRoom!.Members.Single(m => m.UserId == budi.Id).BackOn);

            // A status this client has never heard of must not throw and must not look like leave.
            Fire(chat, budi.Id, "teleporting");
            Assert.Equal(("teleporting", (string?)null), Row(chat, budi.Id));
            Assert.Empty(ctx.Render<DmLeave>(p => p.Add(c => c.Room, chat.ActiveRoom).Add(c => c.CurrentUserId, w.Me.Id).Add(c => c.Strip, true)).Markup.Trim());
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); }
    }

    /// The signed-in user's header (as AsUser) plus a valve: while held, requests wait until released.
    private sealed class HoldableUser(string nik) : DelegatingHandler(new HttpClientHandler())
    {
        private volatile TaskCompletionSource? _held;
        public void Hold() => _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => Interlocked.Exchange(ref _held, null)?.SetResult();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Headers.TryAddWithoutValidation("X-Test-Nik", nik);
            if (_held is { } held) await held.Task.WaitAsync(ct);
            return await base.SendAsync(request, ct);
        }
    }

    /// Polls an explicit condition. The ceiling only stops a hung run; it is not the thing being measured.
    private static async Task Until(Func<bool> condition, string what)
    {
        var ceiling = DateTime.UtcNow.AddSeconds(90);
        while (!condition())
        {
            if (DateTime.UtcNow > ceiling) throw new Xunit.Sdk.XunitException($"Gave up waiting for {what}.");
            await Task.Delay(25);
        }
    }

    private static (string? Status, string? BackOn) Row(ChatState chat, Guid userId)
    {
        var r = chat.DirectRooms.Single(r => r.RecipientUserId == userId);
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
