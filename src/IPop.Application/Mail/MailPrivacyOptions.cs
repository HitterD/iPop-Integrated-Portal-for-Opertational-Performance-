namespace IPop.Application.Mail;

/// Mail section of appsettings ("Mail:HideNik"). Office rule (2026-12-17): the NIK is admin-only, and a person's own
/// NIK is the only one a normal user may see. While true, the Mail API blanks every NIK it would send to a normal user
/// and refuses NIKs as keys (compose, draft, group members, sender filter): people are addressed by user id.
/// It stays false until every Mail client (web, phone, composer) addresses people by user id.
public sealed class MailPrivacyOptions
{
    public bool HideNik { get; set; }
}
