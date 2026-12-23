using IPop.Application.Mail;

namespace IPop.Web.Services;

/// Who a reply goes to, and the header's To / Cc names. One place for the rules so the thread's
/// per-message buttons, the toolbar, the keyboard shortcuts and Quick reply all agree.
public static class MailAddressing
{
    public sealed record ReplyPlan(List<MemberSearchRow> To, List<MemberSearchRow> Cc, string? Notice)
    {
        public List<MailGroupSummary> ToGroups { get; init; } = [];
        public List<MailGroupSummary> CcGroups { get; init; } = [];
    }

    /// Reply all with the complete list from /reply-all: every typed To/Cc person (the detail only
    /// carries 50) and the groups as chips, so the reply reaches what the original reached.
    public static ReplyPlan ForReplyAll(MailDetail d, Guid? myId, ReplyAllInfo full)
    {
        var expanded = d with { Recipients = d.Recipients.Where(r => r.RecipientType == "from").Concat(full.People).ToList() };
        var basePlan = ForReply(expanded with { RecipientTotal = full.People.Count, RecipientGroups = [] }, myId, all: true);
        List<MailGroupSummary> Groups(string field) => full.Groups.Where(g => g.Field == field)
            .Select(g => new MailGroupSummary(g.Id, g.Kind, g.Name, g.Count)).ToList();
        var toGroups = Groups("to");
        var ccGroups = Groups("cc");
        // My own mail sent only as Cc (or only to Cc groups): those become the To line.
        if (basePlan.To.Count == 0 && toGroups.Count == 0) { toGroups = ccGroups; ccGroups = []; }
        // "No other recipients" is wrong when groups fill the To line; other notices (an inactive sender) stay.
        var notice = basePlan.To.Count == 0 && toGroups.Count > 0 && d.SenderId == myId ? null : basePlan.Notice;
        return new ReplyPlan(basePlan.To, basePlan.Cc, notice) { ToGroups = toGroups, CcGroups = ccGroups };
    }

    /// Everyone on the mail but me, by user id (a normal user's detail carries no NIK): the people "Schedule meeting" invites.
    public static List<Guid> MeetingInvitees(MailDetail d, Guid? myId)
        => d.Recipients.Select(r => r.UserId).Append(d.SenderId).Where(id => id != myId).Distinct().ToList();

    public static string ToNames(MailDetail d)
        => string.Join(", ", d.Recipients.Where(r => r.RecipientType == "to").Select(r => r.Name));

    public static string CcNames(MailDetail d)
        => string.Join(", ", d.Recipients.Where(r => r.RecipientType == "cc").Select(r => r.Name));

    public static string ReplySubject(string subject)
        => MailSubjectTags.WithoutInheritedUrgent(subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? subject : $"Re: {subject}");

    public static string ForwardSubject(string subject)
        => MailSubjectTags.WithoutInheritedUrgent(subject.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase) ? subject : $"Fwd: {subject}");

    /// Like Outlook: replying to a mail I sent answers the people I sent it to, never myself.
    /// A sender without an active account (left, EPop archive) can't receive mail: To stays empty
    /// and Notice says why, using their name only.
    public static ReplyPlan ForReply(MailDetail d, Guid? myId, bool all)
    {
        bool IsMe(Guid id) => id == myId;
        var seen = new HashSet<Guid>();
        if (myId is { } mine) seen.Add(mine);
        // The row carries the user id (what Mail sends); its Nik is the server's NIK or, when that is blank (a normal user),
        // the user id again: the composer still sends the row's Nik, and the mail server takes a user id there.
        MemberSearchRow Row(Guid id, string nik, string name) => new(string.IsNullOrEmpty(nik) ? id.ToString() : nik, name, null, null, id);
        IEnumerable<MailRecipient> Of(string type) => d.Recipients.Where(r => r.RecipientType == type && !IsMe(r.UserId));

        var to = new List<MemberSearchRow>();
        var cc = new List<MemberSearchRow>();
        string? notice = null;

        if (IsMe(d.SenderId))
        {
            var toPeople = Of("to").ToList();
            // Sent only as Cc: those are the people the mail went to.
            var primary = toPeople.Count > 0 ? toPeople : Of("cc").ToList();
            foreach (var r in primary) if (seen.Add(r.UserId)) to.Add(Row(r.UserId, r.Nik, r.Name));
            if (all && toPeople.Count > 0)
                foreach (var r in Of("cc")) if (seen.Add(r.UserId)) cc.Add(Row(r.UserId, r.Nik, r.Name));
            // The detail lists at most 50 people and summarises group members by their group, so a
            // reply-all of a big or group mail can't reach everyone: say so instead of silently dropping them.
            var missing = d.RecipientGroups.Count > 0 || d.RecipientTotal > d.Recipients.Count(r => r.RecipientType != "from");
            if (all && missing)
                return new ReplyPlan(to, cc, to.Count == 0
                    ? "This mail went to groups or many people. Add who should get the reply."
                    : "This mail went to groups or many people. Only the people listed by name were added — add the rest yourself.");
            return new ReplyPlan(to, cc, to.Count == 0 ? "This mail has no other recipients to reply to." : null);
        }

        if (d.SenderIsActive && seen.Add(d.SenderId)) to.Add(Row(d.SenderId, d.SenderNik, d.SenderName));
        else if (!d.SenderIsActive)
        {
            seen.Add(d.SenderId);
            notice = $"{d.SenderName} doesn't have an active iPop account, so a reply can't reach them. Add who should get it.";
        }
        // Reply all: the sender is the To; everyone else on the mail is Cc (my own address is already left out).
        if (all && d.CanReplyAll)
        {
            foreach (var r in Of("to").Concat(Of("cc"))) if (seen.Add(r.UserId)) cc.Add(Row(r.UserId, r.Nik, r.Name));
        }
        return new ReplyPlan(to, cc, notice);
    }

    /// Quick reply to exactly this message (not necessarily the one opened from the list).
    /// all: Reply all — everyone but me, Cc kept, never the Bcc; mass mail falls back to the sender.
    public static MailSendRequest QuickReply(MailDetail d, string text, Guid? myId, bool all = false, IReadOnlyList<Guid>? attachmentIds = null)
    {
        var plan = ForReply(d, myId, all);
        return new MailSendRequest(
            Subject: ReplySubject(d.Subject),
            Body: $"{(string.IsNullOrWhiteSpace(text) ? "<p><br/></p>" : TypedHtml(text))}{QuoteOf(d)}",
            To: plan.To.Select(r => r.Key).ToList(),
            Cc: plan.Cc.Select(r => r.Key).ToList(),
            Bcc: [],
            AttachmentIds: attachmentIds is { Count: > 0 } ? attachmentIds : null,
            InReplyToId: d.Id,
            ThreadRootId: d.ThreadRootId ?? d.Id);
    }

    /// A quick reply with the recipients exactly as the composer shows them (the person may have edited the chips).
    public static MailSendRequest QuickReply(MailDetail d, string text, IReadOnlyList<MemberSearchRow> to, IReadOnlyList<MemberSearchRow> cc,
        IReadOnlyList<MemberSearchRow> bcc, IReadOnlyList<Guid>? attachmentIds)
        => QuickReply(d, text, null, false, attachmentIds) with
        {
            To = to.Select(r => r.Key).ToList(), Cc = cc.Select(r => r.Key).ToList(), Bcc = bcc.Select(r => r.Key).ToList(),
        };

    /// Forward from the inline composer: the typed text above the "Forwarded message" block; the original files go along.
    public static MailSendRequest QuickForward(MailDetail d, string text, Guid? myId, IReadOnlyList<MemberSearchRow> to,
        IReadOnlyList<MemberSearchRow> cc, IReadOnlyList<MemberSearchRow> bcc, IReadOnlyList<Guid>? attachmentIds, IReadOnlyList<Guid> forwardIds)
    {
        var typed = string.IsNullOrWhiteSpace(text) ? "" : TypedHtml(text);
        return new MailSendRequest(
            Subject: ForwardSubject(d.Subject),
            Body: typed + MailForward.Body(d, myId),
            To: to.Select(r => r.Key).ToList(), Cc: cc.Select(r => r.Key).ToList(), Bcc: bcc.Select(r => r.Key).ToList(),
            AttachmentIds: attachmentIds is { Count: > 0 } ? attachmentIds : null,
            ForwardAttachmentIds: forwardIds);
    }

    /// Plain typed text as one HTML paragraph (line breaks kept).
    public static string TypedHtml(string text)
        => $"<p>{System.Net.WebUtility.HtmlEncode(text.Trim()).Replace("\r\n", "\n").Replace("\n", "<br/>")}</p>";

    /// Reply all only when it is allowed and would reach someone Reply doesn't.
    public static bool ReplyAllReachesMore(MailDetail d, Guid? myId)
    {
        if (!d.CanReplyAll) return false;
        // A group (or more than the 50 people the detail lists) is not in Recipients, but Reply all reaches it.
        if (d.RecipientGroups.Count > 0 || d.RecipientTotal > d.Recipients.Count(r => r.RecipientType != "from")) return true;
        var one = ForReply(d, myId, all: false);
        var all = ForReply(d, myId, all: true);
        return all.To.Count + all.Cc.Count > one.To.Count + one.Cc.Count;
    }

    /// Who a reply goes to: "Jason Kristanto" or "Jason Kristanto, Kevin Austin Widjaja · Cc Alphin Santoso +3".
    public static string ReplyToLabel(MailDetail d, Guid? myId, bool all)
    {
        var plan = ForReply(d, myId, all);
        static string Names(List<MemberSearchRow> rows, int max)
            => string.Join(", ", rows.Take(max).Select(r => MailReceiptView.TitleCase(r.Name))) + (rows.Count > max ? $" +{rows.Count - max}" : "");
        if (plan.To.Count == 0)
            return d.SenderId == myId ? "no one yet (no other recipients)" : MailReceiptView.TitleCase(d.SenderName);
        var to = Names(plan.To, 2);
        return plan.Cc.Count == 0 ? to : $"{to} · Cc {Names(plan.Cc, 1)}";
    }

    /// A plain-text body as safe markup: every mail sink renders the body as HTML, so plain text
    /// (older out-of-office replies) must be encoded or an onerror handler in it would run.
    public static string PlainToHtml(string? text)
        => "<div style=\"white-space:pre-wrap\">" + System.Net.WebUtility.HtmlEncode(text ?? "") + "</div>";

    public static string QuoteOf(MailDetail d)
    {
        var stamp = d.SentAt?.ToLocalTime().ToString("ddd, dd MMM yyyy 'at' HH:mm") ?? "earlier";
        return $"""
            <details class="mail-quote">
              <summary class="mail-quote-toggle" title="Show quoted message">⋯</summary>
              <div class="mail-quote-inner">
                <div class="mail-quote-attr">On {stamp}, {System.Net.WebUtility.HtmlEncode(d.SenderName)} wrote:</div>
                <blockquote>{(d.IsHtml ? d.Body : PlainToHtml(d.Body))}</blockquote>
              </div>
            </details>
            """;
    }
}
