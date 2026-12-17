using IPop.Application.Chat;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Chat;

/// The polls of one batch of messages, parsed once, with the legacy NIK voters of ALL of them resolved by ONE users query
/// (and none at all unless a poll still holds NIK entries). <see cref="Content"/> is what a viewer may see.
internal sealed class PollBatch
{
    private readonly Dictionary<Guid, PollVotes.ParsedPoll> _parsed = [];
    private IReadOnlyDictionary<string, Guid>? _nikToId;

    /// Null when no message in the batch is a poll with votes: the common case costs a string prefix check per message.
    public static async Task<PollBatch?> BuildAsync(IPopDbContext db, IEnumerable<ChatMessage> messages, CancellationToken ct)
    {
        PollBatch? batch = null;
        HashSet<string>? niks = null;
        foreach (var m in messages)
        {
            if (m.IsDeleted || PollVotes.Parse(m.Content) is not { } parsed) continue;
            (batch ??= new())._parsed[m.Id] = parsed;
            foreach (var k in parsed.LegacyKeys) (niks ??= new(StringComparer.OrdinalIgnoreCase)).Add(k);
        }
        if (batch is null || niks is null) return batch;
        var list = niks.ToList();
        var rows = await db.Users.AsNoTracking().Where(u => list.Contains(u.Nik)).Select(u => new { u.Nik, u.Id }).ToListAsync(ct);
        batch._nikToId = rows.GroupBy(r => r.Nik, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
        return batch;
    }

    public static string Content(PollBatch? batch, ChatMessage m)
        => batch is not null && batch._parsed.TryGetValue(m.Id, out var p) ? p.Render(m.Content, batch._nikToId) : m.Content;
}
