namespace IPop.Web.Services;

/// Which messages of a conversation the reading pane shows. The pane follows the message that was picked in the list
/// (BIGIS 104): that message is on top and open, everything older stays folded under "Earlier", and replies that
/// arrived AFTER it are not rendered at all, so nothing marks them read, records a read receipt for them or hints
/// that they exist.
public static class MailThreadWindow
{
    /// A thread page is newest first. Returns the messages from `selected` downwards and how many newer ones were dropped.
    /// `keepMine` (after the reader sent a reply) keeps the reader's own newer messages, so the reply that was just
    /// sent is visible. When `selected` is not in the list (a draft, a message paged too far back) nothing is dropped.
    public static (List<MailSummary> Shown, int Hidden) From(
        IReadOnlyList<MailSummary> newestFirst, Guid selected, bool keepMine = false, string? myNik = null)
    {
        var at = -1;
        for (var i = 0; i < newestFirst.Count && at < 0; i++)
            if (newestFirst[i].Id == selected) at = i;
        if (at <= 0) return ([.. newestFirst], 0);

        var shown = new List<MailSummary>(newestFirst.Count - at);
        for (var i = 0; i < at; i++)
            if (keepMine && IsMine(newestFirst[i], myNik)) shown.Add(newestFirst[i]);
        var hidden = at - shown.Count;
        for (var i = at; i < newestFirst.Count; i++) shown.Add(newestFirst[i]);
        return (shown, hidden);
    }

    private static bool IsMine(MailSummary m, string? myNik)
        => myNik is not null && string.Equals(m.SenderNik, myNik, StringComparison.OrdinalIgnoreCase);
}
