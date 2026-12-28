using IPop.Application.Mail;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

// Alias: see MailService.cs.
using MailEntity = IPop.Core.Entities.Mail;

namespace IPop.Infrastructure.Mail;

/// Needs action for mail: URGENT ends with a reply (or Done), SIGN only with Done; throwing your own copy away ends both.
/// Always called after the save, with CancellationToken.None, and never fails what the person did.
public sealed partial class MailService
{
    /// Signature of an out-of-office reply: it is not the person answering.
    private const string AutoReplySignature = "auto-reply";

    /// The effect hangs on the seeded ids, so a renamed tag keeps it and a tag Admin added never gets one.
    private static NotificationTag? EffectOf(Guid tagId) =>
        tagId == MailOfficialTags.Urgent ? NotificationTag.Urgent
        : tagId == MailOfficialTags.Sign ? NotificationTag.Sign
        : tagId == MailOfficialTags.Kpi ? NotificationTag.Kpi
        : tagId == MailOfficialTags.Info ? NotificationTag.Info
        : null;

    private static string TargetKeyOf(Guid mailId) => NotificationTargetKey.For("mail", mailId);

    /// The mail left the sender's hands (a scheduled one: only now). An answer to an URGENT mail is what it waited for.
    private Task ResolveRepliedAsync(MailEntity sent) => sent.InReplyToId is Guid parent && needs is not null
        ? needs.ResolveAsync([sent.SenderId], TargetKeyOf(parent), NotificationNeed.Urgent, CancellationToken.None)
        : Task.CompletedTask;

    /// This person moved their own copies to Trash or deleted them: they are done with SIGN and URGENT.
    private async Task ResolveDeletedAsync(Guid userId, IReadOnlyCollection<Guid> mailIds)
    {
        if (needs is null || mailIds.Count == 0) return;
        try
        {
            var keys = mailIds.Select(TargetKeyOf).ToList();
            // One look first: a bulk delete is mostly mail that waits for nothing.
            var open = await db.NotificationDeliveries.AsNoTracking()
                .Where(d => d.UserId == userId && d.NeedsResolvedAt == null && d.TargetKey != null && keys.Contains(d.TargetKey)
                    && (d.Needs == NotificationNeed.Sign || d.Needs == NotificationNeed.Urgent))
                .Select(d => new { d.TargetKey, d.Needs }).Distinct().ToListAsync(CancellationToken.None);
            foreach (var o in open) await needs.ResolveAsync([userId], o.TargetKey!, o.Needs!, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Needs action of {Count} deleted mail(s) could not be closed; the person can still press Done.", mailIds.Count);
        }
    }

    /// After publishing. The notification is written by a worker, so what it asks for may already have happened, and a mail
    /// invitation gets its meeting only after the send: Calendar asks for the answer when it saves the meeting, this covers
    /// a meeting that was there first (scheduled mail, a late retry). Safe to repeat.
    private async Task SettleNeedsAsync(MailEntity mail, IReadOnlyCollection<NotificationTag> tags, IReadOnlyCollection<Guid> notified)
    {
        if (needs is null) return;
        try
        {
            var (ct, key, now) = (CancellationToken.None, TargetKeyOf(mail.Id), DateTime.UtcNow);
            var meeting = await db.Meetings.AsNoTracking()
                .Where(m => m.SourceMailId == mail.Id && m.OrganizerId == mail.SenderId && m.Status == MeetingStatus.Active && m.EndAt > now)
                .OrderBy(m => m.StartAt).Select(m => new { m.Id, m.EndAt }).FirstOrDefaultAsync(ct);
            if (meeting is not null)
            {
                var unanswered = await db.MeetingAttendees.AsNoTracking()
                    .Where(a => a.MeetingId == meeting.Id && a.RsvpStatus == "pending" && notified.Contains(a.UserId)).Select(a => a.UserId).ToListAsync(ct);
                await needs.RequireAsync(unanswered, key, NotificationNeed.Rsvp, meeting.EndAt, ct);
            }

            var (urgent, sign) = (tags.Contains(NotificationTag.Urgent), tags.Contains(NotificationTag.Sign));
            if (!urgent && !sign) return;
            var kept = await db.MailRecipients.AsNoTracking()
                .Where(r => r.MailId == mail.Id && r.Folder != "trash" && notified.Contains(r.UserId)).Select(r => r.UserId).ToListAsync(ct);
            var deleted = notified.Except(kept).ToList();
            if (sign) await needs.ResolveAsync(deleted, key, NotificationNeed.Sign, ct);
            if (!urgent) return;
            var replied = await db.Mails.AsNoTracking()
                .Where(m => m.InReplyToId == mail.Id && m.Status == "sent" && m.Signature != AutoReplySignature && notified.Contains(m.SenderId))
                .Select(m => m.SenderId).Distinct().ToListAsync(ct);
            await needs.ResolveAsync(deleted.Union(replied).ToList(), key, NotificationNeed.Urgent, ct);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Mail {MailId}: needs action could not be brought up to date after notifying.", mail.Id);
        }
    }
}
