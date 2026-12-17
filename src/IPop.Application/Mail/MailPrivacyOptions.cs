namespace IPop.Application.Mail;

/// Mail section of appsettings ("Mail:HideNik"). Office rule (2026-12-17): the NIK is admin-only, and a person's own
/// NIK is the only one a normal user may see. While true, the Mail API blanks every NIK it would send to a normal user
/// and refuses NIKs as keys (compose, draft, group members, sender filter): people are addressed by user id.
/// Off by default: the web and phone clients (composer and quick reply included) are on user ids, but the installed Windows
/// Notifier still replies to mail by NIK (src/IPop.Notifier/Ui/popup-loaders.js replyPlan), so turn it on (Mail__HideNik=true,
/// or change this default) only once a Notifier that addresses by user id is the minimum version.
public sealed class MailPrivacyOptions
{
    public bool HideNik { get; set; }
}
