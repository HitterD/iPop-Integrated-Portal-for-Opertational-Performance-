using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Mail;

/// A recalled mail must not live on in its recipients' notifications. Recall is the only action that takes a mail away from
/// other people: every delete works on the caller's own copy, so it leaves notifications alone.
public static class MailRecallNotifications
{
    /// The key "mail.new" is published with.
    public static string KeyOf(Guid mailId) => $"new-{mailId:N}";

    /// Stages the cleanup with the recall; the caller saves with TargetNotifications.SaveSkippingDeletedAsync. The queued job
    /// runs <see cref="CleanAsync"/> once the recall is committed: MailNotifyWorker may have written the notification after
    /// this looked and checked the mail before the recall was visible.
    public static async Task StageAsync(IPopDbContext db, Guid mailId, DateTime now, CancellationToken ct)
    {
        await NotificationCleanup.StageMessageDeletedAsync(db, "mail", KeyOf(mailId), ct);
        db.MailNotifyJobs.Add(new MailNotifyJob { Id = Guid.NewGuid(), MailId = mailId, CreatedAt = now, NextAttemptAt = now });
    }

    /// Replaces the text if the mail is recalled and a notification still shows it. Safe to repeat.
    public static async Task CleanAsync(IPopDbContext db, Guid mailId, CancellationToken ct)
    {
        if (!await db.Mails.AnyAsync(m => m.Id == mailId && m.Status == "recalled", ct)) return;
        var key = $"mail-{KeyOf(mailId)}";
        if (!await db.NotificationRequests.AnyAsync(r => r.Client.ClientId == "mail" && r.IdempotencyKey == key && r.Body != NotificationCleanup.DeletedText, ct)) return;
        await NotificationCleanup.StageMessageDeletedAsync(db, "mail", KeyOf(mailId), ct);
        await TargetNotifications.SaveSkippingDeletedAsync(db, ct);
    }
}
