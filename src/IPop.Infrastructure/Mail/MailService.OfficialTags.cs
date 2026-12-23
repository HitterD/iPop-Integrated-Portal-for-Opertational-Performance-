using IPop.Application.Mail;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Mail;

/// Official tags picked from the Tag menu, stored with the mail (see MailOfficialTags). Never read from the subject.
public sealed partial class MailService
{
    /// Send: every id must be an active official tag, otherwise nothing is sent and the sender is told
    /// (a tag Admin switched off while the message was open must not vanish silently). A tag the subject does not show
    /// ("[URGENT]") is left out: recipients must be able to see why a mail behaves differently.
    private async Task<(List<Guid> Ids, SendMailResult? Error)> CheckOfficialTagsAsync(IReadOnlyList<Guid>? ids, string subject, CancellationToken ct)
    {
        if (ids is not { Count: > 0 }) return ([], null);
        var wanted = ids.Distinct().ToList();
        if (wanted.Count > MailSubjectTags.MaxChips) return ([], new SendMailResult(false, null, "too_many_tags"));
        var active = await ActiveOfficialAsync(wanted, ct);
        if (active.Count != wanted.Count) return ([], new SendMailResult(false, null, "invalid_official_tag"));
        return (active.Where(t => subject.Contains($"[{t.Name}]", StringComparison.OrdinalIgnoreCase)).Select(t => t.Id).ToList(), null);
    }

    private Task<List<MailTag>> ActiveOfficialAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
        => db.MailTags.AsNoTracking().Where(t => ids.Contains(t.Id) && t.OwnerUserId == null && t.IsActive).ToListAsync(ct);

    private void AddOfficialTags(Guid mailId, IEnumerable<Guid> ids)
        => db.MailOfficialTags.AddRange(ids.Select(id => new MailOfficialTag { MailId = mailId, TagId = id }));

    /// Drafts: an autosave never fails over a tag, so ids that are not (or no longer) an active official tag are left out.
    /// An older client sends no ids at all: tags picked earlier stay as long as the subject it saves still starts with them.
    private async Task SyncDraftOfficialTagsAsync(Guid mailId, IReadOnlyList<Guid>? ids, string subject, CancellationToken ct)
    {
        var have = await db.MailOfficialTags.Where(x => x.MailId == mailId).ToListAsync(ct);
        if (ids is null && have.Count == 0) return;
        var active = await ActiveOfficialAsync((ids ?? have.Select(x => x.TagId)).Distinct().Take(MailSubjectTags.MaxChips).ToList(), ct);
        if (ids is null)
        {
            var known = MailSubjectTags.Index(active.Select(MailTagCatalog.ToDto), []);
            var shown = MailSubjectTags.SplitLeading(subject, known, _ => true).Tags;
            active = active.Where(t => shown.Any(s => s.Id == t.Id)).ToList();
        }
        db.MailOfficialTags.RemoveRange(have.Where(x => active.All(t => t.Id != x.TagId)));
        AddOfficialTags(mailId, active.Select(t => t.Id).Where(id => have.All(x => x.TagId != id)));
    }
}
