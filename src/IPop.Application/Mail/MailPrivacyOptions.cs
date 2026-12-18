namespace IPop.Application.Mail;

/// Mail section of appsettings ("Mail:HideNik"). Office rule (2026-12-17): the NIK is admin-only, and a person's own
/// NIK is the only one a normal user may see. While true, the Mail API blanks every NIK it would send to a normal user
/// and refuses NIKs as keys (compose, draft, group members, sender filter): people are addressed by user id.
/// Off in code, on in prod through config: every client addresses people by user id (web, phone, composer, quick reply, and the
/// Windows Notifier since 1.9.3: popup-loaders.js replyPlan uses user ids, the NIK is only a fallback for an older server).
/// Notifier 1.9.4 is mandatory for all users (release feed, 2026-12-18). Prod sets Mail__HideNik=true in the ipop-base ConfigMap
/// (deploy/k8s/apps/ipop-base/config.yaml); dev, test and staging keep this default (off), or set false there to roll back.
public sealed class MailPrivacyOptions
{
    public bool HideNik { get; set; }
}
