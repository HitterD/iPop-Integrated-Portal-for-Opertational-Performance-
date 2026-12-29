using System.Text.Json;
using IPop.Api.Chat;
using IPop.Application.Chat;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Realtime: ONE payload goes to every member of a room, so it can hold nobody's NIK. The REAL ChatNotifier over a hub context that records what it is
/// asked to send (the JSON a client would get), for every event that carries a message or a typing state.
public class ChatNotifierNikTests
{
    private sealed class Sent
    {
        public readonly List<(string Event, string Json)> Items = [];
        public void Add(string evt, object?[] args) => Items.Add((evt, string.Join("\u001e", args.Select(a => JsonSerializer.Serialize(a, new JsonSerializerOptions(JsonSerializerDefaults.Web))))));
    }

    private sealed class Proxy(Sent sent) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken ct = default) { sent.Add(method, args); return Task.CompletedTask; }
    }

    private sealed class FakeClients(Sent sent) : IHubClients
    {
        public IClientProxy All => new Proxy(sent);
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => new Proxy(sent);
        public IClientProxy Client(string connectionId) => new Proxy(sent);
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => new Proxy(sent);
        public IClientProxy Group(string groupName) => new Proxy(sent);
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => new Proxy(sent);
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => new Proxy(sent);
        public IClientProxy User(string userId) => new Proxy(sent);
        public IClientProxy Users(IReadOnlyList<string> userIds) => new Proxy(sent);
    }

    private sealed class Hub(Sent sent) : IHubContext<ChatHub>
    {
        public IHubClients Clients { get; } = new FakeClients(sent);
        public IGroupManager Groups => throw new NotSupportedException();
    }

    private const string Theirs = "THEIR-NIK-1", Mine = "MY-NIK-1";

    private static MessageDto Msg(string content = "hi") =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Rina", Theirs, "text", content, DateTime.UtcNow, null, false, null, null, null, null, 0, null,
            [], [], [Theirs, Mine], false, Guid.NewGuid(), MentionedUserIds: [Guid.NewGuid()]);

    private static (ChatNotifier N, Sent S, TestDb Db) Make(bool hide = true, bool strict = true, Microsoft.Extensions.Logging.ILogger<ChatNotifier>? log = null)
    {
        var sent = new Sent(); var db = new TestDb();
        return (new ChatNotifier(new Hub(sent), db.Db, null, log, Options.Create(new ChatPrivacyOptions { HideNik = hide, StrictRedaction = strict })), sent, db);
    }

    [Fact]
    public async Task Messages_edits_thread_replies_pins_and_typing_go_out_without_any_NIK()
    {
        var (n, sent, db) = Make(); using var _ = db;
        var room = Guid.NewGuid();
        await n.NotifyNewMessageAsync(room, Msg(), default);
        await n.NotifyNewMessageAsync(room, Msg() with { ThreadParentId = Guid.NewGuid() }, default);         // goes out as "threadReply"
        await n.NotifyMessageEditedAsync(room, Msg("edited"), default);
        await n.NotifyThreadReplyAsync(room, Msg("reply"), default);
        await n.NotifyPinnedChangeAsync(room, new PinnedChangeDto(room, Guid.NewGuid(), true, "Rina", Msg("Rina pinned a message")), default);
        await n.NotifyTypingAsync(room, Guid.NewGuid(), Theirs, "Rina", true, null, default);
        await n.NotifyTypingAsync(room, Guid.NewGuid(), Theirs, "Rina", false, "conn-1", default);

        Assert.Equal(new[] { "newMessage", "threadReply", "messageEdited", "threadReply", "pinnedChanged", "typingStarted", "typingStopped" }, sent.Items.Select(i => i.Event));
        Assert.All(sent.Items, i => { Assert.DoesNotContain(Theirs, i.Json); Assert.DoesNotContain(Mine, i.Json); });
        // The fields are still there (blank), and the ids an up-to-date client needs are not touched.
        using var doc = JsonDocument.Parse(sent.Items[0].Json);
        Assert.Equal("", doc.RootElement.GetProperty("senderNik").GetString());
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("mentionedNiks").ValueKind);
        Assert.Equal(1, doc.RootElement.GetProperty("mentionedUserIds").GetArrayLength());
        Assert.Equal("", JsonDocument.Parse(sent.Items[5].Json).RootElement.GetProperty("userNik").GetString());
        Assert.NotEqual(Guid.Empty, JsonDocument.Parse(sent.Items[5].Json).RootElement.GetProperty("userId").GetGuid());
    }

    /// The push job is saved together with the message; without this wake-up every toast waited for the worker's 5 s timer.
    [Fact]
    public async Task New_message_wakes_the_push_worker_and_adds_no_second_job()
    {
        using var db = new TestDb();
        var (msg, queue) = (Msg(), new IPop.Infrastructure.Notifications.Push.PushQueue());
        IPop.Infrastructure.Notifications.Push.PushQueue.Add(db.Db, "chat", msg.Id);
        await db.Db.SaveChangesAsync();
        await new ChatNotifier(new Hub(new Sent()), db.Db, queue).NotifyNewMessageAsync(Guid.NewGuid(), msg, default);
        Assert.True(await queue.WaitAsync(IPop.Infrastructure.Notifications.Push.PushLane.Expand, TimeSpan.FromSeconds(5), default));
        Assert.Single(db.Db.PushJobs);
    }

    [Fact]
    public async Task With_the_switch_off_the_older_payload_is_sent_as_before()
    {
        var (n, sent, db) = Make(hide: false); using var _ = db;
        await n.NotifyMessageEditedAsync(Guid.NewGuid(), Msg(), default);
        await n.NotifyTypingAsync(Guid.NewGuid(), Guid.NewGuid(), Theirs, "Rina", true, null, default);
        Assert.Contains(Theirs, sent.Items[0].Json);
        Assert.Contains(Theirs, sent.Items[1].Json);
    }

    [Fact]
    public async Task Without_any_option_registered_the_default_is_to_hide()
    {
        var sent = new Sent(); using var db = new TestDb();
        var n = new ChatNotifier(new Hub(sent), db.Db);
        await n.NotifyMessageEditedAsync(Guid.NewGuid(), Msg(), default);
        Assert.DoesNotContain(Theirs, sent.Items[0].Json);
        Assert.True(new ChatPrivacyOptions().HideNik);
    }

    /// Fail closed for the realtime side: EVERY method of IChatNotifier (so any event added later) is driven with a payload whose every string, NIK-named
    /// ones included, is a marker. None may reach the socket; with the switch off the marker does show up in the messages (the guard is not vacuous).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Every_IChatNotifier_method_sends_no_NIK_and_a_future_one_is_caught_here(bool hide)
    {
        var (n, sent, db) = Make(hide); using var _ = db;
        var methods = typeof(IChatNotifier).GetMethods();
        Assert.True(methods.Length >= 13, "the interface was expected to have all its events");
        foreach (var m in methods)
        {
            var args = m.GetParameters().Select(p => p.ParameterType == typeof(string) && p.Name!.Contains("nik", StringComparison.OrdinalIgnoreCase)
                ? NikFiller.Marker + "-" + p.Name
                : p.ParameterType == typeof(string) ? (p.Name == "excludingConnectionId" ? null : "x")
                : p.ParameterType == typeof(IEnumerable<Guid>) ? new List<Guid> { Guid.NewGuid() }
                : NikFiller.Build(p.ParameterType, 0, p.Name)).ToArray();
            await (Task)m.Invoke(n, args)!;
        }
        Assert.True(sent.Items.Count >= 10, $"most methods send something ({sent.Items.Count})");
        if (hide) Assert.All(sent.Items, i => Assert.DoesNotContain(NikFiller.Marker, i.Json));
        else Assert.Contains(sent.Items, i => i.Json.Contains(NikFiller.Marker));
    }

    private sealed record Unruled(Guid Id, string senderNik);

    private sealed class Capture : Microsoft.Extensions.Logging.ILogger<ChatNotifier>
    {
        public readonly List<string> Errors = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? ex, Func<TState, Exception?, string> f)
        { if (level >= Microsoft.Extensions.Logging.LogLevel.Error) Errors.Add(f(state, ex)); }
    }

    [Fact]
    public async Task A_payload_with_a_NIK_and_no_rule_is_dropped_and_logged_in_production_and_throws_in_strict_mode()
    {
        var log = new Capture();
        var (prod, sent, db) = Make(strict: false, log: log); using var _ = db;
        await prod.Send(new Proxy(sent), "somethingNew", new Unruled(Guid.NewGuid(), Theirs), default);      // does NOT throw: the saved change must not turn into a 500
        Assert.Empty(sent.Items);                                                                            // and nothing half-redacted goes out
        Assert.Single(log.Errors);
        Assert.Contains("Unruled", log.Errors[0]);
        Assert.DoesNotContain(Theirs, log.Errors[0]);

        var (strict, sent2, db2) = Make(strict: true); using var _2 = db2;
        await Assert.ThrowsAsync<InvalidOperationException>(() => strict.Send(new Proxy(sent2), "somethingNew", new Unruled(Guid.NewGuid(), Theirs), default));
        Assert.Empty(sent2.Items);
    }
}
