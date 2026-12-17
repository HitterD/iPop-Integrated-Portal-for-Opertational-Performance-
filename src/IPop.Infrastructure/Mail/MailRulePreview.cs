using IPop.Application.Mail;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Mail;

/// Rules & filters preview: which of the reader's own latest received messages a "sender contains …" rule would label.
/// It reads only the caller's Inbox. Rules also match a sender's NIK when mail arrives, but a preview that answered
/// to NIK text would let anyone probe other people's NIKs, so it looks at the name and address people already see.
public static class MailRulePreview
{
    public const int Window = 200;
    public const int MaxSamples = 3;
    public const int MaxNeedle = 200;

    public static async Task<MailRulePreviewDto> RunAsync(IPopDbContext db, Guid userId, string? senderContains, CancellationToken ct)
    {
        var recent = await db.MailRecipients.AsNoTracking()
            .Where(r => r.UserId == userId && r.Folder == "inbox" && r.Mail.SenderId != userId)
            .OrderByDescending(r => r.Mail.SentAt ?? r.CreatedAt)
            .Take(Window)
            .Select(r => new MailRulePreviewRow(r.Mail.Sender.Name, r.Mail.Sender.Email, r.Mail.Subject))
            .ToListAsync(ct);

        var needle = (senderContains ?? "").Trim();
        if (needle.Length == 0 || needle.Length > MaxNeedle) return new MailRulePreviewDto(recent.Count, 0, []);

        var hits = recent.Where(m => Has(m.SenderName, needle) || Has(m.SenderEmail, needle)).ToList();
        return new MailRulePreviewDto(recent.Count, hits.Count, hits.Take(MaxSamples).ToList());
    }

    private static bool Has(string? text, string needle) => text?.Contains(needle, StringComparison.OrdinalIgnoreCase) == true;
}
