using System.Text.Json;
using IPop.Api.Notifications;
using IPop.Infrastructure.Notifications.Push;
using IPop.Notifier.Core;
using Microsoft.AspNetCore.SignalR;
using Xunit;

namespace IPop.Tests;

/// BIGIS #162: a chat room read on the web / phone closes its popup and toast in the Notifier. The event is
/// "chatRead" { roomId } on /hubs/notification, sent through DesktopToastSink.ChatReadAsync (the chat side calls it).
public class NotifierChatReadTests
{
    private sealed class Proxy(List<(string User, string Method, object?[] Args)> log, string user) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken ct = default) { log.Add((user, method, args)); return Task.CompletedTask; }
    }

    private sealed class FakeClients(List<(string User, string Method, object?[] Args)> log) : IHubClients
    {
        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Client(string connectionId) => throw new NotSupportedException();
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy Group(string groupName) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy User(string userId) => new Proxy(log, userId);
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
    }

    private sealed class Hub(List<(string User, string Method, object?[] Args)> log) : IHubContext<NotificationHub>
    {
        public IHubClients Clients { get; } = new FakeClients(log);
        public IGroupManager Groups => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_server_sends_chatRead_with_the_room_id_to_that_users_connections()
    {
        var log = new List<(string User, string Method, object?[] Args)>();
        var user = Guid.NewGuid(); var room = Guid.NewGuid();
        await new DesktopToastSink(new Hub(log)).ChatReadAsync(user, room, CancellationToken.None);

        var sent = Assert.Single(log);
        Assert.Equal(user.ToString(), sent.User);
        Assert.Equal("chatRead", sent.Method);
        Assert.Equal(ChatReadEvent.Name, sent.Method); // the same name the app listens to
        // What the app receives: { "roomId": "<guid>" }, which the app reads back.
        var json = JsonSerializer.Serialize(Assert.Single(sent.Args), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal($"{{\"roomId\":\"{room}\"}}", json);
        Assert.Equal([room.ToString()], ChatReadEvent.RoomsOf(JsonDocument.Parse(json).RootElement));
    }

    [Fact]
    public async Task A_sink_that_does_not_know_chatRead_does_nothing()
    {
        IDesktopToastSink sink = new Old();
        await sink.ChatReadAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None); // default: no-op, no error
    }

    private sealed class Old : IDesktopToastSink
    {
        public Task SendAsync(Guid userId, PushPayload payload, CancellationToken ct) => Task.CompletedTask;
    }

    [Theory]
    [InlineData("{\"roomId\":\"11111111-2222-4333-8444-555555555555\"}", "11111111-2222-4333-8444-555555555555")]
    [InlineData("{\"RoomId\":\"11111111-2222-4333-8444-555555555555\"}", "11111111-2222-4333-8444-555555555555")]
    [InlineData("\"11111111-2222-4333-8444-555555555555\"", "11111111-2222-4333-8444-555555555555")]
    [InlineData("[\"11111111-2222-4333-8444-555555555555\"]", "11111111-2222-4333-8444-555555555555")]
    [InlineData("{\"roomId\":\"11111111222243338444555555555555\"}", "11111111-2222-4333-8444-555555555555")]
    public void The_app_reads_the_room_from_the_payload_shapes_the_server_may_send(string payload, string expected) =>
        Assert.Equal([expected], ChatReadEvent.RoomsOf(JsonDocument.Parse(payload).RootElement));

    [Theory]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("{}")]
    [InlineData("{\"roomId\":\"not-a-guid\"}")]
    [InlineData("{\"roomId\":{\"deep\":{\"deeper\":{\"deepest\":\"11111111-2222-4333-8444-555555555555\"}}}}")]
    [InlineData("[[[[\"11111111-2222-4333-8444-555555555555\"]]]]")]
    public void Anything_else_closes_nothing_and_never_throws(string payload) =>
        Assert.Empty(ChatReadEvent.RoomsOf(JsonDocument.Parse(payload).RootElement));
}
