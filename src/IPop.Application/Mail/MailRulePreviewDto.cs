namespace IPop.Application.Mail;

/// One message a rule would have labelled. Only what the reader already sees in the list: sender name and address,
/// subject. Never a NIK or a job title.
public sealed record MailRulePreviewRow(string SenderName, string? SenderEmail, string Subject);

/// "Would match 12 of your last 200 messages": Scanned = how many recent received messages were looked at.
public sealed record MailRulePreviewDto(int Scanned, int Matched, IReadOnlyList<MailRulePreviewRow> Samples);
