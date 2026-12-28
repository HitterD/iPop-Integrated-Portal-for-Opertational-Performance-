using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Claims;
using IPop.Api.Chat;
using IPop.Api.Endpoints;
using IPop.Application.Chat;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Notifications.Push;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// "chatRead" to the Notifier: once to the READER, only when the read position really moved, whatever the reader's
/// read-receipt setting, and a failing or hanging sink never fails or slows MarkRead / POST /api/chat/rooms/{id}/read.
public class ChatReadNotifierTests
{
    private sealed class Sink : IDesktopToastSink
    {
        public readonly ConcurrentQueue<(Guid User, Guid Room)> Calls = new();
        public Func<Task> Behavior = () => Task.CompletedTask;
        public Task SendAsync(Guid userId, PushPayload payload, CancellationToken ct) => Task.CompletedTask;
        public Task ChatReadAsync(Guid userId, Guid roomId, CancellationToken ct) { Calls.Enqueue((userId, roomId)); return Behavior(); }
    }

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

    private sealed class Realtime : IRealtime
    {
        public readonly ConcurrentQueue<(string Nik, string Evt, object? Payload)> Sent = new();
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) { Sent.Enqueue((nik, evt, payload)); return Task.CompletedTask; }
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    public class SeenNotifier : System.Reflection.DispatchProxy
    {
        public int SeenUpdates;
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a)
        {
            if (m?.Name == nameof(IChatNotifier.NotifySeenUpdateAsync)) SeenUpdates++;
            return Task.CompletedTask;
        }
    }

    private sealed class Rig : IDisposable
    {
        public readonly TestDb Db = new();
        public readonly Sink Sink = new();
        public readonly Realtime Rt = new();
        public readonly Guid Room;
        public readonly IPop.Core.Entities.User Reader, Sender;

        public Rig(bool readerReceipts = true)
        {
            Reader = Db.AddUser("R1");
            Sender = Db.AddUser("S1");
            Room = Db.AddRoom().Id;
            Db.AddMember(Room, Reader.Id);
            Db.AddMember(Room, Sender.Id);
            Db.AddSettings(Reader.Id, Room, s => s.ReadReceiptsEnabled = readerReceipts);
        }

        public Guid FromSender(DateTime? at = null) => Db.AddMessage(Room, Sender.Id, at: at).Id;

        public static ClaimsPrincipal Principal(IPop.Core.Entities.User u) =>
            new(new ClaimsIdentity([new Claim("sub", u.Id.ToString()), new Claim("nik", u.Nik)], "test"));

        public Task MarkReadViaHub(IPop.Core.Entities.User who, Guid messageId)
        {
            var hub = new ChatHub(new ChatService(Db.Db), System.Reflection.DispatchProxy.Create<IChatNotifier, SeenNotifier>(),
                Db.Db, new Perms(), Rt, Sink) { Context = new Ctx(Principal(who)) };
            return hub.MarkRead(messageId);
        }

        public async Task<IResult> ReadViaEndpoint(IPop.Core.Entities.User who, IChatNotifier? notifier = null)
        {
            var http = new DefaultHttpContext { User = Principal(who) };
            return await ChatEndpoints.MarkRoomReadAsync(Room, http, new ChatService(Db.Db),
                notifier ?? System.Reflection.DispatchProxy.Create<IChatNotifier, SeenNotifier>(), Db.Db, Rt, default, Sink);
        }

        public async Task<List<(Guid User, Guid Room)>> Settled(int expected)
        {
            for (var i = 0; i < 100 && Sink.Calls.Count < expected; i++) await Task.Delay(20);
            await Task.Delay(150); // long enough for an unexpected extra call to show up
            return [.. Sink.Calls];
        }

        public void Dispose() => Db.Dispose();
    }

    private static DateTime Ago(int minutes) => DateTime.UtcNow.AddMinutes(-minutes);

    [Fact]
    public async Task Hub_read_signals_the_reader_once_and_never_the_sender()
    {
        using var r = new Rig();
        var msg = r.FromSender();

        await r.MarkReadViaHub(r.Reader, msg);

        Assert.Equal([(r.Reader.Id, r.Room)], await r.Settled(1));
    }

    /// The reader's tabs: one "read up to here" per real advance; a repeat from the page is silent, one from outside re-reads the list.
    [Fact]
    public async Task The_readers_tabs_hear_of_a_read_only_when_it_moved()
    {
        using var r = new Rig();
        var at = Ago(3);
        var msg = r.FromSender(at);

        await r.MarkReadViaHub(r.Reader, msg);
        await r.MarkReadViaHub(r.Reader, msg);
        await r.ReadViaEndpoint(r.Reader);

        var sent = r.Rt.Sent.Where(e => e.Evt.StartsWith("chatRoom")).ToList();
        Assert.Equal([("R1", RealtimeEvents.ChatRoomRead), ("R1", RealtimeEvents.ChatRoomsChanged)], sent.Select(e => (e.Nik, e.Evt)));
        Assert.Equal([r.Room, at], Assert.IsType<RealtimeArgs>(sent[0].Payload).Values);
    }

    [Fact]
    public async Task Hub_read_that_moves_nothing_sends_no_signal()
    {
        using var r = new Rig();
        var msg = r.FromSender();

        await r.MarkReadViaHub(r.Reader, msg);
        await r.MarkReadViaHub(r.Reader, msg);   // another tab / reconnect re-reads the same message

        Assert.Single(await r.Settled(1));
    }

    [Fact]
    public async Task Hub_reading_an_older_message_does_not_signal_again_but_a_newer_one_does()
    {
        using var r = new Rig();
        var older = r.FromSender(Ago(10));
        var newer = r.FromSender(Ago(5));

        await r.MarkReadViaHub(r.Reader, newer);
        await r.MarkReadViaHub(r.Reader, older);          // position already past it
        Assert.Single(await r.Settled(1));

        var newest = r.FromSender(Ago(1));
        await r.MarkReadViaHub(r.Reader, newest);
        Assert.Equal(2, (await r.Settled(2)).Count);
    }

    [Fact]
    public async Task Hub_read_by_a_non_member_sends_nothing()
    {
        using var r = new Rig();
        var stranger = r.Db.AddUser("X1");

        await r.MarkReadViaHub(stranger, r.FromSender());

        Assert.Empty(await r.Settled(0));
    }

    [Fact]
    public async Task Receipts_off_still_signals_the_reader_but_writes_no_ReadAt()
    {
        using var r = new Rig(readerReceipts: false);
        var msg = r.FromSender();

        await r.MarkReadViaHub(r.Reader, msg);

        Assert.Equal([(r.Reader.Id, r.Room)], await r.Settled(1));
        Assert.All(r.Db.Verify().ChatReadReceipts.Where(x => x.UserId == r.Reader.Id), x => Assert.Null(x.ReadAt));
    }

    [Fact]
    public async Task Failing_sink_does_not_fail_hub_mark_read()
    {
        using var r = new Rig();
        r.Sink.Behavior = () => throw new InvalidOperationException("hub down");
        var msg = r.FromSender();

        await r.MarkReadViaHub(r.Reader, msg);   // must not throw

        Assert.Single(await r.Settled(1));
        Assert.NotNull(r.Db.Verify().ChatRoomUserSettings.Single(s => s.UserId == r.Reader.Id).LastReadMessageAt);
    }

    [Fact]
    public async Task Hanging_sink_does_not_slow_mark_read_or_the_endpoint()
    {
        using var r = new Rig();
        r.Sink.Behavior = () => new TaskCompletionSource().Task;   // never completes
        var sw = Stopwatch.StartNew();

        await r.MarkReadViaHub(r.Reader, r.FromSender());
        var other = r.Db.AddUser("R2");
        r.Db.AddMember(r.Room, other.Id);
        var result = await r.ReadViaEndpoint(other);

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"took {sw.Elapsed}");
        Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
    }

    [Fact]
    public async Task Endpoint_signals_the_reader_once_and_a_repeat_sends_nothing()
    {
        using var r = new Rig();
        r.FromSender();

        var first = await r.ReadViaEndpoint(r.Reader);
        var again = await r.ReadViaEndpoint(r.Reader);

        Assert.Equal(204, ((IStatusCodeHttpResult)first).StatusCode);
        Assert.Equal(204, ((IStatusCodeHttpResult)again).StatusCode);
        Assert.Equal([(r.Reader.Id, r.Room)], await r.Settled(1));
    }

    [Fact]
    public async Task Hub_then_endpoint_for_the_same_advance_signals_only_once()
    {
        using var r = new Rig();
        var msg = r.FromSender();

        await r.MarkReadViaHub(r.Reader, msg);    // the web page read it first
        await r.ReadViaEndpoint(r.Reader);        // then the Notifier's "Mark as read" for the same message

        Assert.Single(await r.Settled(1));
    }

    [Fact]
    public async Task Endpoint_with_receipts_off_signals_the_reader_without_a_seen_update()
    {
        using var r = new Rig(readerReceipts: false);
        r.FromSender();
        var notifier = System.Reflection.DispatchProxy.Create<IChatNotifier, SeenNotifier>();

        await r.ReadViaEndpoint(r.Reader, notifier);

        Assert.Equal([(r.Reader.Id, r.Room)], await r.Settled(1));
        Assert.Equal(0, ((SeenNotifier)(object)notifier).SeenUpdates);   // the sender learns nothing
    }

    [Fact]
    public async Task Failing_sink_does_not_fail_the_endpoint()
    {
        using var r = new Rig();
        r.Sink.Behavior = () => Task.FromException(new TimeoutException("hub slow"));
        r.FromSender();

        var result = await r.ReadViaEndpoint(r.Reader);

        Assert.Equal(204, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Single(await r.Settled(1));
    }

    [Fact]
    public async Task Endpoint_for_an_empty_room_or_a_non_member_sends_nothing()
    {
        using var r = new Rig();
        Assert.Equal(204, ((IStatusCodeHttpResult)await r.ReadViaEndpoint(r.Reader)).StatusCode);   // no messages

        r.FromSender();
        var stranger = r.Db.AddUser("X2");
        Assert.IsAssignableFrom<IResult>(await r.ReadViaEndpoint(stranger));                          // Forbid

        Assert.Empty(await r.Settled(0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Route_binding_resolves_the_optional_sink_and_logger_from_DI(bool sinkRegistered)
    {
        using var r = new Rig();
        r.FromSender();
        var services = new ServiceCollection()
            .AddSingleton<IChatService>(new ChatService(r.Db.Db))
            .AddSingleton(System.Reflection.DispatchProxy.Create<IChatNotifier, SeenNotifier>())
            .AddSingleton<IPop.Infrastructure.Persistence.IPopDbContext>(r.Db.Db)
            .AddSingleton<IRealtime>(new Realtime())
            .AddLogging();
        if (sinkRegistered) services.AddSingleton<IDesktopToastSink>(r.Sink);
        var sp = services.BuildServiceProvider();
        var handler = RequestDelegateFactory.Create((Delegate)ChatEndpoints.MarkRoomReadAsync,
            new RequestDelegateFactoryOptions { ServiceProvider = sp, RouteParameterNames = ["roomId"] }).RequestDelegate;
        var http = new DefaultHttpContext { RequestServices = sp, User = Rig.Principal(r.Reader) };
        http.Request.RouteValues["roomId"] = r.Room.ToString();

        await handler(http);

        Assert.Equal(204, http.Response.StatusCode);
        Assert.Equal(sinkRegistered ? 1 : 0, (await r.Settled(sinkRegistered ? 1 : 0)).Count);
    }
}
