using IPop.Application.Mail;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Mail;

/// Folder list filtered by a subject tag. Tags live in the subject text, which SQL cannot parse, so each batch is
/// narrowed with a LIKE and then checked exactly in memory (the same parser that draws the chips); batches continue
/// by cursor until the page is full.
public sealed partial class MailService
{
    private const int TagBatchSize = 100;
    private const int MaxTagBatches = 30;

    /// The tag being filtered on: the LIKE pre-filter and the full known set the exact check needs.
    /// Total is set once the first batch has counted, so later batches skip that query.
    private sealed record TagScope(MailTagDto Tag, IReadOnlyDictionary<string, MailTagDto> Known, string Like, int? Total = null);

    /// Loose on purpose: "[ KPI ]", "[kpi]" and "[Big  Team]" all parse as the tag, so the SQL pre-filter only asks for
    /// the name's words between a "[" and a "]" and leaves the exact decision to MailSubjectTags (chips and filter agree).
    private static string TagLikePattern(MailTagDto tag)
    {
        var words = tag.Name.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_"));
        return "%[%" + string.Join("%", words) + "%]%";
    }

    private async Task<int> TagTotalAsync(IQueryable<MailRecipient> query, TagScope tag, CancellationToken ct)
        => (await query.Select(r => r.Mail.Subject).ToListAsync(ct)).Count(s => MailSubjectTags.HasTag(s, tag.Tag, tag.Known));

    private async Task<PagedResult<MailSummaryDto>> GetTaggedFolderAsync(Guid userId, MailFolder folder, int page, int pageSize, MailSearchRequest search, Dictionary<Guid, OwnMail> own, CancellationToken ct)
    {
        if (page < 1) page = 1;
        pageSize = Math.Clamp(pageSize < 1 ? 20 : pageSize, 1, 100);
        var known = await MailTagCatalog.KnownAsync(db, userId, ct);
        if (!known.TryGetValue(MailSubjectTags.Normalize(search.Tag!), out var tag))
            return new PagedResult<MailSummaryDto>([], 0, page, pageSize);

        var scope = new TagScope(tag, known, TagLikePattern(tag));
        var plain = search with { Tag = null };
        var cursor = search.After;
        var skip = cursor is null ? (page - 1) * pageSize : 0;
        var need = skip + pageSize + 1;      // one extra match only tells whether there is a next page
        var matched = new List<MailSummaryDto>();
        var total = 0;
        for (var batch = 0; batch < MaxTagBatches; batch++)
        {
            var res = await GetFolderPageAsync(userId, folder, 1, TagBatchSize, plain with { After = cursor }, scope with { Total = batch == 0 ? null : total }, own, ct);
            if (batch == 0) total = res.TotalCount;
            matched.AddRange(res.Items.Where(i => MailSubjectTags.HasTag(i.Subject, tag, known)));
            cursor = res.NextCursor;
            if (matched.Count >= need || cursor is null) break;
        }

        var items = matched.Skip(skip).Take(pageSize).ToList();
        string? next = cursor;                       // examined everything up to here without filling the page
        if (matched.Count > skip + pageSize && items.Count > 0)
        {
            var last = items[^1];
            next = new ListCursor(last.IsPinned, (IsScheduledList(folder, search) ? last.ScheduledAt : null) ?? last.ReceivedAt ?? DateTime.MinValue, last.Id).Encode();
        }
        return new PagedResult<MailSummaryDto>(items, total, page, pageSize, next);
    }
}
