using System.Linq.Expressions;
using IPop.Core.Entities;

namespace IPop.Infrastructure.Mail;

/// The author's own copy of a mail is never unread: nobody "reads" what they wrote. This is decided when the row
/// is read, not stored, so mail from before the rule is covered too. The Inbox keeps the stored flag, so what
/// is shown there always agrees with the Inbox badge (and mail to yourself can stay unread there).
public sealed partial class MailService
{
    private static Expression<Func<MailRecipient, bool>> UnreadForOwner(Guid userId) => r =>
        !r.IsRead && (r.Folder == "inbox" || (r.RecipientType != "from" && r.Mail.SenderId != userId));

    private static bool ShownRead(bool isRead, string folder, string recipientType, Guid userId, Guid senderId)
        => isRead || (folder != "inbox" && (recipientType == "from" || senderId == userId));
}
