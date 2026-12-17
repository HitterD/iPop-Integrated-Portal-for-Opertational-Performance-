using System.Text.Json;
using IPop.Api.Calls;
using Microsoft.AspNetCore.SignalR;

namespace IPop.Tests;

/// An IHubContext&lt;CallHub&gt; that records what each "user:{id}" group was sent, serialized the way SignalR's JSON
/// protocol would (web casing), so a test can check the exact payload a browser receives.
internal sealed class RecordingHub : IHubContext<CallHub>
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly List<(string Group, string Method, string Json)> sent = [];

    public IReadOnlyList<(string Group, string Method, string Json)> Sent { get { lock (sent) return sent.ToList(); } }

    /// Everything the user's hub group received, joined.
    public string JsonFor(Guid userId) => string.Join("\n", Sent.Where(s => s.Group == $"user:{userId}").Select(s => s.Json));

    public IHubClients Clients => new HubClients(this);
    public IGroupManager Groups => throw new NotSupportedException();

    private void Record(string group, string method, object?[] args)
    {
        lock (sent) sent.Add((group, method, JsonSerializer.Serialize(args, Web)));
    }

    private sealed class HubClients(RecordingHub hub) : IHubClients
    {
        public IClientProxy Group(string groupName) => new Proxy(hub, groupName);
        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Client(string connectionId) => throw new NotSupportedException();
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy User(string userId) => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
    }

    private sealed class Proxy(RecordingHub hub, string group) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            hub.Record(group, method, args);
            return Task.CompletedTask;
        }
    }
}
