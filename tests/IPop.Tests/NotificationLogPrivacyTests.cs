using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IPop.Tests;

/// The server log is readable outside iPop (Grafana, 14 days): a chat notification may leave ids there,
/// never what was written, who wrote it or what the room is called.
public class NotificationLogPrivacyTests
{
    private const string Sender = "Budi Hartono", Room = "Payroll Closed Group", Text = "@Sari password server: Rahasia-9981";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mention_logs_message_room_and_recipient_ids_only(bool broadcastFails)
    {
        using var t = new TestDb();
        var (recipient, room) = Seed(t);
        var log = new Capture<NotificationGateway>();
        var messageId = Guid.NewGuid();

        await new NotificationGateway(log, t.Verify(), new Broadcast(broadcastFails))
            .SendMentionNotificationAsync(recipient.Id, Sender, Room, Text, true, default, messageId, room.Id);

        var line = Assert.Single(log.Lines, l => l.Level == LogLevel.Information).Text;
        Assert.Contains(messageId.ToString(), line);
        Assert.Contains(room.Id.ToString(), line);
        Assert.Contains(recipient.Id.ToString(), line);
        AssertNothingPersonal(log);
        Assert.Equal(Text, Assert.Single(t.Verify().NotificationRequests).Body);   // the notification itself is unchanged
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Emergency_logs_message_and_room_ids_and_a_recipient_count_only(bool broadcastFails)
    {
        using var t = new TestDb();
        var (recipient, room) = Seed(t);
        var log = new Capture<NotificationGateway>();
        var messageId = Guid.NewGuid();

        await new NotificationGateway(log, t.Verify(), new Broadcast(broadcastFails))
            .SendEmergencyNotificationAsync([recipient.Id], Sender, Room, Text, default, room.Id, messageId: messageId);

        var line = Assert.Single(log.Lines, l => l.Level == LogLevel.Warning).Text;
        Assert.Contains(messageId.ToString(), line);
        Assert.Contains(room.Id.ToString(), line);
        Assert.Contains("1 recipient", line);
        AssertNothingPersonal(log);
        Assert.Equal(Text, Assert.Single(t.Verify().NotificationRequests).Body);
    }

    /// The worker that turns a stored mention into a notification logs on every failure and when it gives up.
    [Theory]
    [InlineData(0)]
    [InlineData(ChatMentionNotifyWorker.MaxAttempts - 1)]
    public async Task Failing_mention_worker_logs_ids_only(int earlierAttempts)
    {
        using var t = new TestDb();
        var (recipient, room) = Seed(t);
        var sender = t.AddUser(Sender);
        t.AddMember(room.Id, sender.Id); t.AddMember(room.Id, recipient.Id);
        var message = new ChatMessage { Id = Guid.NewGuid(), RoomId = room.Id, SenderId = sender.Id, Type = "text", Content = Text, CreatedAt = DateTime.UtcNow };
        t.Db.ChatMessages.Add(message);
        t.Db.ChatMentions.Add(new ChatMention { Id = Guid.NewGuid(), MessageId = message.Id, UserId = recipient.Id, NotifyAttempts = earlierAttempts, CreatedAt = DateTime.UtcNow });
        t.Db.SaveChanges();
        var log = new Capture<ChatMentionNotifyWorker>();
        var services = new ServiceCollection()
            .AddScoped(_ => t.Verify())
            .AddScoped<IPop.Application.Chat.INotificationGateway, FailingGateway>()
            .BuildServiceProvider();

        using var worker = new ChatMentionNotifyWorker(services.GetRequiredService<IServiceScopeFactory>(), log);
        await worker.StartAsync(default);
        for (var i = 0; i < 100 && log.Lines.Count == 0; i++) await Task.Delay(50);
        await worker.StopAsync(default);

        Assert.NotEmpty(log.Lines);
        AssertNothingPersonal(log);
    }

    private static (User Recipient, ChatRoom Room) Seed(TestDb t)
    {
        var recipient = t.AddUser("Sari");
        var room = new ChatRoom { Id = Guid.NewGuid(), Type = "group", Name = Room, IsActive = true, CreatedAt = DateTime.UtcNow, LastMessageAt = DateTime.UtcNow };
        t.Db.ChatRooms.Add(room);
        t.Db.SaveChanges();
        return (recipient, room);
    }

    private static void AssertNothingPersonal<T>(Capture<T> log)
    {
        foreach (var (_, text) in log.Lines)
            foreach (var secret in new[] { Sender, Room, Text, "Rahasia-9981" })
                Assert.DoesNotContain(secret, text);
    }

    private sealed class Broadcast(bool fails) : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) =>
            fails ? throw new InvalidOperationException("hub down") : Task.CompletedTask;
    }

    private sealed class FailingGateway : IPop.Application.Chat.INotificationGateway
    {
        public Task SendMentionNotificationAsync(Guid recipientId, string senderName, string roomName, string preview, bool isHighPriority, CancellationToken ct, Guid? messageId = null, Guid? roomId = null, Guid? senderId = null) =>
            throw new InvalidOperationException("database down");
        public Task SendEmergencyNotificationAsync(IReadOnlyList<Guid> recipientIds, string senderName, string roomName, string content, CancellationToken ct, Guid? roomId = null, Guid? senderId = null, Guid? messageId = null) =>
            throw new InvalidOperationException("database down");
    }

    /// Everything a sink could store: the rendered line, each structured value and the exception.
    private sealed class Capture<T> : ILogger<T>
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, string Text)> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> kv ? string.Join(" ", kv.Select(p => $"{p.Key}={p.Value}")) : "";
            Lines.Enqueue((level, $"{formatter(state, ex)} {values} {ex}"));
        }
    }
}
