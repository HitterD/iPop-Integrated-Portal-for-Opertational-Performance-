using IPop.Web.Services;

namespace IPop.Web.Components.Mail;

/// Who the inline composer sends to. The mode proposes (Reply: the sender; Reply all: sender in To, everyone else in Cc,
/// my own address left out; Forward: nobody); the person can remove chips and add people, and switching mode afterwards
/// keeps those edits.
public partial class MailQuickReply
{
    private List<MemberSearchRow> toRows = [], ccRows = [], bccRows = [];
    private bool showCc, showBcc;
    private HashSet<string> fresh = new(StringComparer.OrdinalIgnoreCase);
    // The person's own edits, so a mode switch does not undo them.
    private readonly HashSet<string> removed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<MemberSearchRow>> added = new() { ["To"] = [], ["Cc"] = [], ["Bcc"] = [] };

    private void ResetRecipients()
    {
        toRows = []; ccRows = []; bccRows = []; showCc = showBcc = false;
        removed.Clear();
        foreach (var l in added.Values) l.Clear();
        fresh.Clear();
    }

    private void Recompute()
    {
        var plan = mode == MailReplyMode.Forward
            ? new MailAddressing.ReplyPlan([], [], null)
            : MailAddressing.ForReply(Target, MyNik, mode == MailReplyMode.ReplyAll);
        toRows = plan.To.Where(r => !removed.Contains(r.Nik)).Concat(added["To"]).ToList();
        ccRows = plan.Cc.Where(r => !removed.Contains(r.Nik)).Concat(added["Cc"]).ToList();
        bccRows = added["Bcc"].ToList();
        if (ccRows.Count > 0) showCc = true;
        if (plan.Notice is { } notice && mode != MailReplyMode.Forward && toRows.Count == 0) Toasts.Show(notice, ToastKind.Warning);
    }

    private List<MemberSearchRow> RowsFor(string row) => row switch { "Cc" => ccRows, "Bcc" => bccRows, _ => toRows };

    private void AddRecipient(string row, MemberSearchRow? r)
    {
        if (r is null) return;
        var already = new[] { ("To", toRows), ("Cc", ccRows), ("Bcc", bccRows) }.FirstOrDefault(x => x.Item2.Any(p => p.Nik.Equals(r.Nik, StringComparison.OrdinalIgnoreCase)));
        if (already.Item2 is not null) { Flash($"Already in {already.Item1}"); return; }
        removed.Remove(r.Nik);
        added[row].Add(r);
        RowsFor(row).Add(r);
        StateHasChanged();
    }

    private void RemoveRecipient(string row, MemberSearchRow r)
    {
        RowsFor(row).Remove(r);
        if (added[row].RemoveAll(x => x.Nik.Equals(r.Nik, StringComparison.OrdinalIgnoreCase)) == 0) removed.Add(r.Nik);
        StateHasChanged();
    }
}
