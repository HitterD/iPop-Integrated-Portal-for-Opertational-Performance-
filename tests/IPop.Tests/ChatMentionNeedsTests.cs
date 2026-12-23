using System.Security.Claims;
using IPop.Api.Chat;
using IPop.Api.Endpoints;
using IPop.Application.Chat;
using IPop.Application.Notifications;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// "Needs action" of an @mention: done when the reader's position has passed every mention of that room (the Dashboard rule).
public class ChatMentionNeedsTests
{
    private sealed class Ctx(ClaimsPrincipal user) : HubCallerContext
    {
        public override string ConnectionId => "c1";
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => user;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => default;
        public override void Abort() { }
    }

    private sealed class Perms : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string code, string? dept, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class Silent : IRealtime, INotificationRealtimeBroadcaster
    {
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    public class Quiet : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a) => Task.CompletedTask;
    }

    private sealed class Broken : INotificationNeeds
    {
        public int Calls;
        public Task ResolveAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, CancellationToken ct)
        { Calls++; throw new InvalidOperationException("notifications down"); }
        public Task RequireAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, DateTime? until, CancellationToken ct) => Task.CompletedTask;
    }

    private static DateTime Ago(int minutes) => DateTime.UtcNow.AddMinutes(-minutes);

    private sealed class Rig : IDisposable
    {
        public readonly TestDb Db = new();
        public readonly User Reader, Other, Sender;
        public readonly Guid Room;

        public Rig(bool receipts = true)
        {
            Reader = Db.AddUser("R1"); Other = Db.AddUser("O1"); Sender = Db.AddUser("S1");
            Room = Db.AddRoom("group", "Line 2").Id;
            foreach (var u in new[] { Reader, Other, Sender }) Db.AddMember(Room, u.Id);
            Db.AddSettings(Reader.Id, Room, s => s.ReadReceiptsEnabled = receipts);
        }

        public Guid Plain(DateTime at) => Db.AddMessage(Room, Sender.Id, at: at).Id;

        /// A message that mentions the person, with the notification the worker would have written for it.
        public Guid Mention(DateTime at, User? who = null, bool notify = true)
        {
            who ??= Reader;
            var id = Db.AddMessage(Room, Sender.Id, at: at).Id;
            Db.Db.ChatMentions.Add(new ChatMention { Id = Guid.NewGuid(), MessageId = id, UserId = who.Id, CreatedAt = at, NotifiedAt = notify ? at : null });
            Db.Db.SaveChanges();
            if (notify)
                new NotificationGateway(NullLogger<NotificationGateway>.Instance, Db.Db, new Silent())
                    .SendMentionNotificationAsync(who.Id, "Sam", "Line 2", "hi", true, default, id, Room, Sender.Id).GetAwaiter().GetResult();
            return id;
        }

        public INotificationNeeds Needs(IPopDbContext db) => new NotificationNeeds(db, NullLogger<NotificationNeeds>.Instance);

        /// Mention notifications of the person that still wait for a reply.
        public int Open(User? who = null)
        {
            var id = (who ?? Reader).Id;
            return Db.Verify().NotificationDeliveries.Count(d => d.UserId == id && d.Needs == NotificationNeed.Reply && d.NeedsResolvedAt == null);
        }

        private static ClaimsPrincipal Principal(User u) => new(new ClaimsIdentity([new Claim("sub", u.Id.ToString()), new Claim("nik", u.Nik)], "test"));

        public Task Hub(Guid messageId, INotificationNeeds? needs = null)
        {
            var db = Db.Verify();
            var hub = new ChatHub(new ChatService(db), System.Reflection.DispatchProxy.Create<IChatNotifier, Quiet>(), db, new Perms(), new Silent(),
                needs: needs ?? Needs(db)) { Context = new Ctx(Principal(Reader)) };
            return hub.MarkRead(messageId);
        }

        public Task<IResult> Endpoint(INotificationNeeds? needs = null)
        {
            var db = Db.Verify();
            return ChatEndpoints.MarkRoomReadAsync(Room, new DefaultHttpContext { User = Principal(Reader) }, new ChatService(db),
                System.Reflection.DispatchProxy.Create<IChatNotifier, Quiet>(), db, new Silent(), default, needs: needs ?? Needs(db));
        }

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task Reading_only_part_of_the_room_keeps_every_mention_open()
    {
        using var r = new Rig();
        var first = r.Mention(Ago(10));
        r.Mention(Ago(5));

        await r.Hub(first);

        Assert.Equal(2, r.Open());   // one group: all done or all waiting
    }

    [Fact]
    public async Task Reading_past_the_mention_resolves_it_and_only_for_the_reader()
    {
        using var r = new Rig();
        r.Mention(Ago(10));
        r.Mention(Ago(10), r.Other);
        var later = r.Plain(Ago(1));

        await r.Hub(later);

        Assert.Equal(0, r.Open());
        Assert.Equal(1, r.Open(r.Other));
        Assert.All(r.Db.Verify().NotificationDeliveries.Where(d => d.UserId == r.Reader.Id), d => Assert.Null(d.ReadAt));   // read state is not ours to change
    }

    [Fact]
    public async Task Read_receipts_off_still_resolves()
    {
        using var r = new Rig(receipts: false);
        var msg = r.Mention(Ago(10));

        await r.Hub(msg);

        Assert.Equal(0, r.Open());
    }

    [Fact]
    public async Task Mark_as_read_from_the_notifier_resolves()
    {
        using var r = new Rig();
        r.Mention(Ago(10));

        await r.Endpoint();

        Assert.Equal(0, r.Open());
    }

    [Fact]
    public async Task A_failing_resolve_never_fails_the_read()
    {
        using var r = new Rig();
        var msg = r.Mention(Ago(10));
        var broken = new Broken();

        await r.Hub(msg, broken);
        var result = await r.Endpoint(broken);

        Assert.Equal(2, broken.Calls);
        Assert.Equal(204, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.NotNull(r.Db.Verify().ChatRoomUserSettings.Single(s => s.UserId == r.Reader.Id).LastReadMessageAt);
    }

    [Fact]
    public async Task A_mention_already_read_when_the_worker_notifies_it_does_not_wait()
    {
        using var r = new Rig();
        var msg = r.Mention(Ago(1), notify: false);
        await r.Hub(msg);   // the chat was open: read before the worker ran

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddScoped(_ =>
        {
            var ctx = new IPopDbContext(r.Db.Options);
            ctx.SavedChanges += (_, _) => { if (ctx.ChangeTracker.Entries<ChatMention>().Any(e => e.Entity.NotifiedAt != null)) done.TrySetResult(); };
            return ctx;
        });
        services.AddScoped<INotificationGateway>(sp => new NotificationGateway(NullLogger<NotificationGateway>.Instance, sp.GetRequiredService<IPopDbContext>(), new Silent()));
        services.AddScoped<INotificationNeeds>(sp => r.Needs(sp.GetRequiredService<IPopDbContext>()));
        await using var provider = services.BuildServiceProvider();
        var worker = new ChatMentionNotifyWorker(provider.GetRequiredService<IServiceScopeFactory>());
        await worker.StartAsync(default);
        try { await done.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { await worker.StopAsync(default); }   // TestDb is one connection: no reads while the worker runs

        Assert.Equal(1, r.Db.Verify().NotificationDeliveries.Count(d => d.UserId == r.Reader.Id));
        Assert.Equal(0, r.Open());
    }

    [Theory]
    [InlineData("clear-history")]
    [InlineData("delete-for-me")]
    public async Task Clearing_the_chat_resolves_its_mentions(string action)
    {
        using var w = new ChatNikPrivacyWorld();
        var gateway = new NotificationGateway(NullLogger<NotificationGateway>.Instance, w.T.Db, new Silent());
        await gateway.SendMentionNotificationAsync(w.Me.Id, "Ra", "Line 2", "hi", true, default, w.Mention.Id, w.Group.Id, w.Ra.Id);
        var (app, c) = await w.StartAsync(configure: b => b.Services.AddScoped<INotificationNeeds>(sp =>
            new NotificationNeeds(sp.GetRequiredService<IPopDbContext>(), NullLogger<NotificationNeeds>.Instance)));
        try
        {
            var res = await c.SendAsync(ChatNikPrivacyWorld.Req(HttpMethod.Post, $"/api/chat/rooms/{w.Group.Id}/{action}", ChatNikPrivacyWorld.MeNik));
            res.EnsureSuccessStatusCode();
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }

        Assert.NotNull(w.T.Verify().NotificationDeliveries.Single(d => d.UserId == w.Me.Id).NeedsResolvedAt);
    }
}
