using IPop.Web.Services;

namespace IPop.Web.Pages;

/// The inline reply under the newest message: sending it, handing it to the full editor, and the toolbar's mark of its mode.
public partial class Mail
{
    /// The mode of the open inline reply (null = closed): its toolbar button is marked.
    private MailReplyMode? quickMode;
    private string Cur(MailReplyMode m) => quickMode == m ? "cur" : "";

    /// Forward: while the inline reply is open it switches that same composer to Forward (text and files stay); otherwise
    /// the full editor opens as before.
    private async Task ForwardOrSwitch(MailDetail target)
    {
        if (quickMode is not null && threadStackRef is not null) await threadStackRef.OpenQuickReplyAsync(null, MailReplyMode.Forward);
        else ForwardMessage(target);
    }

    /// Quick reply from the thread (under the newest message): the typed text to exactly the message it answers.
    private async Task<bool> SendQuickReply(MailReplyStart r)
    {
        var niks = r.Attachments.Select(a => a.Id).ToList();
        var me = Auth.Me?.UserId;
        MailSendRequest req;
        if (r.Mode == MailReplyMode.Forward)
            req = MailAddressing.QuickForward(r.Target, r.Text, me, r.To ?? [], r.Cc ?? [], r.Bcc ?? [], niks, (r.ForwardFiles ?? r.Target.Attachments).Select(a => a.Id).ToList());
        else if (r.To is not null)
            req = MailAddressing.QuickReply(r.Target, r.Text, r.To, r.Cc ?? [], r.Bcc ?? [], niks);
        else
            req = MailAddressing.QuickReply(r.Target, r.Text, me, r.All, niks);
        // Reply all of a group / 50+ mail needs the full list and the "Send to N people?" check,
        // which live in the full editor: open it there with the typed text (nothing is lost).
        if (r.Mode == MailReplyMode.ReplyAll && r.Target.CanReplyAll
            && (r.Target.RecipientGroups.Count > 0 || r.Target.RecipientTotal > r.Target.Recipients.Count(x => x.RecipientType != "from")))
        {
            if (!await OpenFullReplyAsync(r)) return false; // the text stays in the quick-reply box
            Toasts.Show("This reply goes to groups or many people — check the recipients, then send.", ToastKind.Info);
            return true;
        }
        if (req.To.Count + req.Cc.Count + req.Bcc.Count == 0)
        {
            Toasts.Show(MailAddressing.ForReply(r.Target, me, all: false).Notice ?? "There is no one to send this reply to.", ToastKind.Warning);
            return false;
        }
        try
        {
            var res = r.Mode == MailReplyMode.Forward ? await MailSvc.ForwardAsync(r.Target.Id, req) : await MailSvc.SendAsync(req);
            if (res?.Success == true)
            {
                Toasts.Show(r.Mode == MailReplyMode.Forward ? "Forwarded." : "Reply sent.", ToastKind.Success);
                await ReloadDetail();
                await ReloadAll();
                if (threadStackRef is not null) await threadStackRef.ReloadAsync(expandLatest: true);
                return true;
            }
            // The typed text stays in the box so nothing is lost.
            Toasts.Show(res?.Error ?? "Couldn't send the reply. Try again.", ToastKind.Error);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Toasts.Show("Couldn't send the reply. Check your connection and try again.", ToastKind.Error);
        }
        return false;
    }

    /// "Open full editor": the composer opens as Reply / Reply all / Forward with what was typed, the recipients and the files.
    private Task OpenFullReply(MailReplyStart r) => OpenFullReplyAsync(r);

    private async Task<bool> OpenFullReplyAsync(MailReplyStart r)
    {
        var typed = string.IsNullOrWhiteSpace(r.Text) ? "<p><br/></p>" : MailAddressing.TypedHtml(r.Text);
        if (r.Mode == MailReplyMode.Forward)
        {
            var subj = r.Target.Subject.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase) ? r.Target.Subject : $"Fwd: {r.Target.Subject}";
            return WithComposer(c =>
            {
                c.OpenForward(r.Target, subj, typed + MailForward.Body(r.Target, Auth.Me?.UserId));
                if (r.To is { Count: > 0 }) c.SetToRows(r.To.ToList());
                if (r.Cc is { Count: > 0 }) c.SetCcRows(r.Cc.ToList());
                if (r.Attachments.Count > 0) c.AddAttachments(r.Attachments);
                if (!string.IsNullOrWhiteSpace(r.Text) || r.Attachments.Count > 0) c.MarkDirty();
            });
        }
        // The people as the inline composer shows them (the person may have edited the chips); groups and 50+ come from the plan.
        var plan = await PlanReplyAsync(r.Target, r.All && r.Target.CanReplyAll);
        var to = r.To?.ToList() ?? plan.To;
        var cc = r.Cc?.ToList() ?? plan.Cc;
        var opened = WithComposer(c =>
        {
            c.OpenNew(r.Target.Id, r.Target.ThreadRootId ?? r.Target.Id, MailAddressing.ReplySubject(r.Target.Subject),
                $"{typed}{QuoteOf(r.Target)}", to);
            if (cc.Count > 0) c.SetCcRows(cc);
            if (r.Bcc is { Count: > 0 }) c.SetBccRows(r.Bcc.ToList());
            if (plan.ToGroups.Count + plan.CcGroups.Count > 0) c.SetGroups(plan.ToGroups, plan.CcGroups);
            if (r.Attachments.Count > 0) c.AddAttachments(r.Attachments);
            // What was typed in the quick reply is unsaved work: closing must keep it in Drafts.
            if (!string.IsNullOrWhiteSpace(r.Text) || r.Attachments.Count > 0) c.MarkDirty();
        });
        if (opened && plan.Notice is not null && r.To is null) Toasts.Show(plan.Notice, ToastKind.Warning);
        return opened;
    }
}
