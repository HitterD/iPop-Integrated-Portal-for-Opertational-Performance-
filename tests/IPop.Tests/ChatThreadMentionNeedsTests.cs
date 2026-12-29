using System.Net;
using Bunit;
using IPop.Application.Chat;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using IPop.Web.Components.Chat;
using IPop.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// An @mention inside a thread stops waiting for a reply once its reader opened the thread past it, or replied there.
public class ChatThreadMentionNeedsTests
{
    private sealed class Silent : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    /// The real chat endpoints; Me is a member of a room of its own, read up to now so only thread mentions are unread.
    private sealed class Rig : IAsyncDisposable
    {
        public readonly ChatNikPrivacyWorld W = new();
        public readonly Guid Room;
        private WebApplication app = default!;
        private HttpClient http = default!;

        private Rig()
        {
            Room = W.T.AddRoom("group", "Line 7").Id;
            W.T.AddMember(Room, W.Me.Id);
            W.T.AddMember(Room, W.Ra.Id);
        }

        public static async Task<Rig> StartAsync()
        {
            var r = new Rig();
            (r.app, r.http) = await r.W.StartAsync(configure: b => b.Services.AddScoped<INotificationNeeds>(sp =>
                new NotificationNeeds(sp.GetRequiredService<IPopDbContext>(), NullLogger<NotificationNeeds>.Instance)));
            return r;
        }

        public ChatMessage Parent(int minutesAgo) => W.T.AddMessage(Room, W.Ra.Id, "parent", at: DateTime.UtcNow.AddMinutes(-minutesAgo));

        /// A message of Ra's, in a thread when a parent is given; with mention = true it mentions Me and has its notification.
        public async Task<ChatMessage> Say(int minutesAgo, ChatMessage? parent = null, bool mention = false)
        {
            var at = DateTime.UtcNow.AddMinutes(-minutesAgo);
            var m = W.T.AddMessage(Room, W.Ra.Id, "hi", at: at);
            m.ThreadParentId = parent?.Id;
            if (mention) W.T.Db.ChatMentions.Add(new ChatMention { Id = Guid.NewGuid(), MessageId = m.Id, UserId = W.Me.Id, CreatedAt = at, NotifiedAt = at });
            W.T.Db.SaveChanges();
            if (mention)
                await new NotificationGateway(NullLogger<NotificationGateway>.Instance, W.T.Db, new Silent())
                    .SendMentionNotificationAsync(W.Me.Id, "Ra", "Line 7", "hi", true, default, m.Id, Room, W.Ra.Id);
            return m;
        }

        public void ReadMainUpTo(ChatMessage m) => W.T.AddSettings(W.Me.Id, Room, s => s.LastReadMessageAt = m.CreatedAt);

        public async Task<HttpStatusCode> ReadThread(ChatMessage parent, ChatMessage upTo, string? nik = null) =>
            (await http.SendAsync(ChatNikPrivacyWorld.Req(HttpMethod.Post, $"/api/chat/messages/{parent.Id}/thread/read",
                nik ?? ChatNikPrivacyWorld.MeNik, body: new { upTo = upTo.Id }))).StatusCode;

        public async Task Reply(ChatMessage parent) =>
            (await http.SendAsync(ChatNikPrivacyWorld.Req(HttpMethod.Post, $"/api/chat/messages/{parent.Id}/thread", ChatNikPrivacyWorld.MeNik,
                body: new { content = "on it", idempotencyKey = Guid.NewGuid() }))).EnsureSuccessStatusCode();

        public int Open() => W.T.Verify().NotificationDeliveries.Count(d => d.UserId == W.Me.Id && d.Needs == NotificationNeed.Reply && d.NeedsResolvedAt == null);

        public async ValueTask DisposeAsync() { http.Dispose(); await app.StopAsync(); await app.DisposeAsync(); W.Dispose(); }
    }

    [Fact]
    public async Task Opening_the_thread_past_the_mention_resolves_it()
    {
        await using var r = await Rig.StartAsync();
        var parent = r.Parent(30);
        r.ReadMainUpTo(parent);
        await r.Say(20, parent, mention: true);
        var last = await r.Say(10, parent);

        Assert.Equal(HttpStatusCode.NoContent, await r.ReadThread(parent, last));

        Assert.Equal(0, r.Open());
    }

    [Fact]
    public async Task A_thread_read_only_part_way_keeps_waiting()
    {
        await using var r = await Rig.StartAsync();
        var parent = r.Parent(30);
        r.ReadMainUpTo(parent);
        var first = await r.Say(20, parent, mention: true);
        var second = await r.Say(10, parent, mention: true);

        await r.ReadThread(parent, first);
        Assert.Equal(2, r.Open());

        await r.ReadThread(parent, second);
        Assert.Equal(0, r.Open());
    }

    [Fact]
    public async Task A_mention_in_another_thread_keeps_the_room_waiting_until_that_thread_is_seen_too()
    {
        await using var r = await Rig.StartAsync();
        var a = r.Parent(40);
        var b = r.Parent(35);
        r.ReadMainUpTo(b);
        var inA = await r.Say(20, a, mention: true);
        var inB = await r.Say(10, b, mention: true);

        await r.ReadThread(a, inA);
        Assert.Equal(2, r.Open());

        await r.ReadThread(b, inB);
        Assert.Equal(0, r.Open());
    }

    [Fact]
    public async Task An_unread_main_room_mention_keeps_waiting_after_the_thread_is_seen()
    {
        await using var r = await Rig.StartAsync();
        var parent = r.Parent(30);
        r.ReadMainUpTo(parent);
        var inThread = await r.Say(20, parent, mention: true);
        await r.Say(10, mention: true);

        await r.ReadThread(parent, inThread);

        Assert.Equal(2, r.Open());
    }

    [Fact]
    public async Task Replying_in_the_thread_resolves_it()
    {
        await using var r = await Rig.StartAsync();
        var parent = r.Parent(30);
        r.ReadMainUpTo(parent);
        await r.Say(20, parent, mention: true);

        await r.Reply(parent);

        Assert.Equal(0, r.Open());
    }

    [Fact]
    public async Task Somebody_outside_the_room_and_a_reply_of_another_thread_change_nothing()
    {
        await using var r = await Rig.StartAsync();
        var a = r.Parent(40);
        var b = r.Parent(35);
        r.ReadMainUpTo(b);
        await r.Say(20, a, mention: true);
        var inB = await r.Say(10, b);

        Assert.Equal(HttpStatusCode.NotFound, await r.ReadThread(a, inB));
        Assert.Equal(HttpStatusCode.NotFound, await r.ReadThread(b, inB, ChatNikPrivacyWorld.BuNik));

        Assert.Equal(1, r.Open());
        Assert.All(r.W.T.Verify().ChatMentions.Where(m => m.UserId == r.W.Me.Id), m => Assert.Null(m.ReadAt));
    }

    // ── The page: a thread counts as seen only while it is attended ──

    private sealed class Server(MessageDto reply) : HttpMessageHandler
    {
        public readonly List<string> Posts = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post) Posts.Add(path);
            var body = request.Method == HttpMethod.Get && path.EndsWith("/thread")
                ? System.Text.Json.JsonSerializer.Serialize(new PagedResult<MessageDto>([reply], 1, 1, 50), System.Text.Json.JsonSerializerOptions.Web)
                : "{}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"), RequestMessage = request });
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // a plain reply too: one held back while Busy is not in the summary once it was seen
    public async Task The_thread_panel_reports_a_reply_as_seen_only_once_the_page_is_attended(bool mention)
    {
        var me = Guid.NewGuid();
        var parentId = Guid.NewGuid();
        var reply = new MessageDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Ra", "", "text", "hi", DateTime.UtcNow,
            null, false, null, null, null, null, 0, null, [], [], [], false, Guid.NewGuid()) with { ThreadParentId = parentId, MentionedUserIds = mention ? [me] : [] };
        var server = new Server(reply);
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var client = new HttpClient(server) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(client, ctx.JSInterop.JSRuntime);
        typeof(AuthState).GetProperty(nameof(AuthState.Me))!.SetValue(auth,
            new DirectoryEmployeeDto("A", "Me", null, null, null, null, null, null, "a@x", null, null, "on", UserId: me));
        var chat = new ChatState(auth, client);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddScoped<PeopleLinks>();
        ctx.Services.AddScoped<CalendarLinks>();
        await chat.SetChatPageMountedAsync(true);
        await chat.SetAttentiveAsync(false);

        var cut = ctx.Render<ThreadPanel>(p => p.Add(m => m.ParentId, parentId));
        cut.WaitForAssertion(() => Assert.Contains("hi", cut.Markup));
        Assert.DoesNotContain($"/api/chat/messages/{parentId}/thread/read", server.Posts);

        await cut.InvokeAsync(() => chat.SetAttentiveAsync(true));

        cut.WaitForAssertion(() => Assert.Contains($"/api/chat/messages/{parentId}/thread/read", server.Posts));
    }
}
