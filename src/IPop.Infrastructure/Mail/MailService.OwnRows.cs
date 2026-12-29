using IPop.Application.Mail;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Mail;

/// What a list row says about mail I wrote: who it went to and how many people read it. Runs once per page (a fixed
/// number of queries, none when the page holds no mail of mine). Only the sender gets this: it includes Bcc people, who
/// are nobody else's business. Names only, never a NIK.
public sealed partial class MailService
{
    private sealed record OwnMail(Guid Id, string Status, DateTime? SentAt, int RecipientCount, string? GroupsJson, string? DraftState,
        string? FirstName, string? FirstType, bool FirstViaGroup);

    /// Mail to myself in my own Inbox stays an ordinary received row.
    private static bool IsOwnRow(MailSummaryDto row, Guid userId) => row.SenderId == userId && row.Folder != "inbox";

    private async Task<PagedResult<MailSummaryDto>> WithOwnRowsAsync(PagedResult<MailSummaryDto> page, Guid userId, CancellationToken ct)
    {
        var ids = page.Items.Where(i => IsOwnRow(i, userId)).Select(i => i.Id).ToList();
        if (ids.Count == 0) return page;

        var mails = await db.Mails.AsNoTracking().Where(m => ids.Contains(m.Id) && m.SenderId == userId)
            .Select(m => new
            {
                m.Id, m.Status, m.SentAt, m.RecipientCount, m.RecipientGroupsJson,
                DraftState = m.Status == "draft" ? m.DraftState : null,
                // Typed people before group members, then To, Cc, Bcc. Only the row id: a projected object makes EF number every
                // recipient in the table (ROW_NUMBER), a single value stays an indexed lookup per mail.
                FirstId = m.Recipients.Where(r => r.RecipientType != "from" && r.UserId != userId)
                    .OrderBy(r => r.ViaGroup ? 1 : 0)
                    .ThenBy(r => r.RecipientType == "to" ? 0 : r.RecipientType == "cc" ? 1 : 2)
                    .ThenBy(r => r.CreatedAt).ThenBy(r => r.Id)
                    .Select(r => (Guid?)r.Id).FirstOrDefault(),
                Since = db.AppSettings.Where(s => s.Key == MailReceipts.TrackedSinceKey).Select(s => s.ValueJson).FirstOrDefault(),
            })
            .ToListAsync(ct);
        var firstIds = mails.Where(m => m.FirstId != null).Select(m => m.FirstId!.Value).ToList();
        var first = await db.MailRecipients.AsNoTracking().Where(r => firstIds.Contains(r.Id))
            .Select(r => new { r.MailId, r.User.Name, r.RecipientType, r.ViaGroup }).ToDictionaryAsync(r => r.MailId, ct);
        // "External" is part of the key so the user is joined once; a navigation inside Count(...) becomes a subquery per
        // mail, with a cost estimate high enough to make PostgreSQL JIT-compile it (200 ms).
        var parts = await db.MailRecipients.AsNoTracking()
            .Where(r => ids.Contains(r.MailId) && r.RecipientType != "from" && r.UserId != userId)
            .GroupBy(r => new { r.MailId, External = r.User.Nik.StartsWith(MailReceipts.ExternalNikPrefix) })
            .Select(g => new { g.Key.MailId, g.Key.External, All = g.Count(), Seen = g.Count(r => r.SeenAt != null) })
            .ToListAsync(ct);
        var counts = parts.GroupBy(p => p.MailId).ToDictionary(g => g.Key, g => (All: g.Sum(p => p.All),
            People: g.Where(p => !p.External).Sum(p => p.All), Read: g.Where(p => !p.External).Sum(p => p.Seen)));
        // Read only: a list never starts the receipts clock. Not stored yet = nothing is tracked yet.
        var since = mails.FirstOrDefault()?.Since is { } json ? TryParseInstant(json) : null;

        var own = mails.Select(m =>
        {
            var f = first.GetValueOrDefault(m.Id);
            return new OwnMail(m.Id, m.Status, m.SentAt, m.RecipientCount, m.RecipientGroupsJson, m.DraftState, f?.Name, f?.RecipientType, f?.ViaGroup ?? false);
        }).ToDictionary(m => m.Id);
        var drafts = await DraftRowsAsync(userId, own.Values.Where(m => m.Status == "draft").ToList(), ct);

        return page with
        {
            Items = page.Items.Select(row =>
            {
                if (!IsOwnRow(row, userId) || !own.TryGetValue(row.Id, out var m)) return row;
                if (m.Status == "draft") return row with { To = drafts.GetValueOrDefault(m.Id) ?? new MailRowToDto(null, 0) };
                var c = counts.GetValueOrDefault(m.Id);
                // Imported EPop mail and mail from before receipts have no read state: no mark, not "nobody read it".
                var tracked = since is { } from && m.SentAt >= from && row.Labels?.Contains(MailReceipts.EpopLabel, StringComparer.OrdinalIgnoreCase) != true;
                return row with
                {
                    To = SentTo(m, c.All),
                    Read = tracked && c.People > 0 ? new MailRowReadDto(c.Read, c.People) : null,
                };
            }).ToList(),
        };
    }

    /// The first recipient (a typed person, else a group) and how many people come after. Null when nothing is known.
    private static MailRowToDto? SentTo(OwnMail m, int people)
    {
        var group = GroupsOf(m.GroupsJson).OrderBy(g => TypeRank(g.Field)).FirstOrDefault();
        if (m.FirstName is not null && (group is null || (!m.FirstViaGroup && TypeRank(m.FirstType!) <= TypeRank(group.Field))))
            return new MailRowToDto(m.FirstName, people - 1);
        if (group is not null) return new MailRowToDto(group.Name, Math.Max(0, people - group.Count));
        // Recalled, or everyone deleted their copy: the names are gone, the number is not.
        return m.RecipientCount > 0 ? new MailRowToDto(null, m.RecipientCount) : null;
    }

    private static List<RecipientGroupCountDto> GroupsOf(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try { return System.Text.Json.JsonSerializer.Deserialize<List<RecipientGroupCountDto>>(json, Json) ?? []; }
        catch (System.Text.Json.JsonException) { return []; }
    }

    /// Drafts keep their recipients as keys (user id, or a NIK in older drafts) until sent.
    private async Task<Dictionary<Guid, MailRowToDto>> DraftRowsAsync(Guid userId, IReadOnlyList<OwnMail> drafts, CancellationToken ct)
    {
        // Only the first few keys of each draft are looked up: enough to name one person even when an account is gone.
        const int Lookup = 3;
        var states = drafts.Select(d => (d.Id, State: DeserializeDraftState(d.DraftState))).Where(x => x.State is not null)
            .Select(x => (x.Id, Keys: DraftKeys(x.State!), Groups: x.State!.Groups ?? [])).ToList();
        if (states.Count == 0) return [];

        var keys = states.SelectMany(s => s.Keys.Take(Lookup)).Select(k => k.Key).Distinct().ToList();
        var ids = keys.Select(k => Guid.TryParse(k, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList();
        var niks = keys.Where(k => !Guid.TryParse(k, out _)).ToList();
        var users = keys.Count == 0 ? [] : await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id) || niks.Contains(u.Nik))
            .Select(u => new { u.Id, u.Nik, u.Name }).ToListAsync(ct);
        string? NameOf(string key) => Guid.TryParse(key, out var id) ? users.FirstOrDefault(u => u.Id == id)?.Name : users.FirstOrDefault(u => u.Nik == key)?.Name;

        var refs = states.SelectMany(s => s.Groups).ToList();
        var groups = refs.Count == 0 ? [] : await DraftGroupsAsync(userId, refs, ct);

        var result = new Dictionary<Guid, MailRowToDto>();
        foreach (var s in states)
        {
            var person = s.Keys.Take(Lookup).Select(k => (Name: NameOf(k.Key), k.Rank)).FirstOrDefault(k => k.Name is not null);
            var chips = s.Groups.Where(g => groups.ContainsKey(g.Id)).OrderBy(g => TypeRank(NormalizeField(g.Field))).ToList();
            var total = s.Keys.Count + chips.Sum(g => groups[g.Id].Count);
            if (person.Name is not null && (chips.Count == 0 || person.Rank <= TypeRank(NormalizeField(chips[0].Field))))
                result[s.Id] = new MailRowToDto(person.Name, total - 1);
            else if (chips.Count > 0)
                result[s.Id] = new MailRowToDto(groups[chips[0].Id].Name, total - groups[chips[0].Id].Count);
        }
        return result;
    }

    private static List<(string Key, int Rank)> DraftKeys(DraftStateJson s) =>
        (s.To ?? []).Select(k => (Key: k, Rank: 0)).Concat((s.Cc ?? []).Select(k => (Key: k, Rank: 1))).Concat((s.Bcc ?? []).Select(k => (Key: k, Rank: 2)))
            .Where(k => !string.IsNullOrWhiteSpace(k.Key)).Select(k => (Key: k.Key.Trim(), k.Rank)).DistinctBy(k => k.Key).ToList();

    private async Task<Dictionary<Guid, (string Name, int Count)>> DraftGroupsAsync(Guid ownerId, IReadOnlyList<MailGroupRef> refs, CancellationToken ct)
    {
        var ids = refs.Select(g => g.Id).Distinct().ToList();
        var shared = await db.DirGroups.AsNoTracking().Where(g => ids.Contains(g.Id) && g.IsActive)
            .Select(g => new { g.Id, g.Name, Count = g.Members.Count(m => m.User.IsActive) }).ToListAsync(ct);
        var mine = refs.All(g => NormalizeKind(g.Kind) != "personal") ? [] : await db.MailGroups.AsNoTracking()
            .Where(g => ids.Contains(g.Id) && g.OwnerId == ownerId)
            .Select(g => new { g.Id, g.Name, Count = g.Members.Count(m => m.User.IsActive) }).ToListAsync(ct);
        return shared.Concat(mine).DistinctBy(g => g.Id).ToDictionary(g => g.Id, g => (g.Name, g.Count));
    }
}
