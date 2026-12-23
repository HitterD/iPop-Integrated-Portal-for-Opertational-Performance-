using System.Net;
using System.Text.RegularExpressions;
using IPop.Application.Tickets;

namespace IPop.Web.Services;

/// What was typed per ticket, and the replies iDesk has not shown back yet. iDesk takes no idempotency key from
/// iPop, so a reply that may have arrived is looked up in the chat (FindDelivered) before it is sent again.
/// Kept in PageCache (memory only, wiped on sign-out) so leaving Tickets doesn't lose an unsent reply.
public sealed partial class TicketReplies
{
    public sealed class Reply(string text, DateTime sentAt, HashSet<string>? known)
    {
        public string Text { get; } = text;
        public DateTime SentAt { get; } = sentAt;
        /// Message ids already in the chat when it was first sent; null when the chat had not been read.
        public HashSet<string>? Known { get; } = known;
        public string? Error { get; private set; }
        public bool Sending { get; private set; } = true;
        public bool Accepted { get; private set; }
        /// The failure left it unknown whether iDesk got it.
        public bool MayHaveArrived { get; private set; }

        public void Retry() { Sending = true; Error = null; }
        public void Fail(string error, bool mayHaveArrived) { Sending = false; Error = error; MayHaveArrived = mayHaveArrived; }
        public void Accept() { Sending = false; Error = null; Accepted = true; }
    }

    private readonly Dictionary<Guid, string> drafts = [];
    private readonly Dictionary<Guid, List<Reply>> pending = [];
    private readonly HashSet<string> claimed = [];

    public string Draft(Guid ticket) => drafts.GetValueOrDefault(ticket, "");
    public void SetDraft(Guid ticket, string text) => drafts[ticket] = text;
    public IReadOnlyList<Reply> Pending(Guid ticket) => pending.TryGetValue(ticket, out var list) ? list : [];

    public Reply Add(Guid ticket, string text, DateTime sentAt, IEnumerable<string>? known)
    {
        var reply = new Reply(text, sentAt, known?.ToHashSet());
        if (!pending.TryGetValue(ticket, out var list)) pending[ticket] = list = [];
        list.Add(reply);
        return reply;
    }

    public void Remove(Guid ticket, Reply reply)
    {
        if (pending.TryGetValue(ticket, out var list)) list.Remove(reply);
    }

    /// My own message in the chat that is this reply: same words, new since it was sent, not taken by another reply.
    public TicketMessageDto? FindDelivered(Reply reply, IReadOnlyList<TicketMessageDto> chat)
    {
        var text = Normalize(reply.Text);
        return chat.FirstOrDefault(m => m.Mine && !claimed.Contains(m.Id)
            && (reply.Known is { } known ? !known.Contains(m.Id) : m.CreatedAt >= reply.SentAt.AddMinutes(-2))
            && Normalize(m.Content) == text);
    }

    public void Delivered(Guid ticket, Reply reply, string messageId)
    {
        claimed.Add(messageId);
        Remove(ticket, reply);
    }

    /// Drops the replies the chat now shows. Accepted ones pick first, so one that failed can't take the message
    /// of a later reply with the same words.
    public void Settle(Guid ticket, IReadOnlyList<TicketMessageDto> chat)
    {
        foreach (var reply in Pending(ticket).Where(r => r.Accepted || r.MayHaveArrived && !r.Sending).OrderByDescending(r => r.Accepted).ToList())
            if (FindDelivered(reply, chat) is { } hit) Delivered(ticket, reply, hit.Id);
    }

    /// The same clean-up iDesk applies to chat text, on both sides of the comparison.
    private static string Normalize(string text)
    {
        var s = text.Replace("\r\n", "\n");
        s = WebUtility.HtmlDecode(Tags().Replace(Breaks().Replace(s, "\n"), "")).Replace('\u00A0', ' ');
        s = Spaces().Replace(s, " ");
        s = AroundNewline().Replace(s, "\n");
        return ManyNewlines().Replace(s, "\n\n").Trim();
    }

    [GeneratedRegex(@"<br\s*/?>|</(p|div|li|h[1-6])>", RegexOptions.IgnoreCase)] private static partial Regex Breaks();
    [GeneratedRegex("<[^>]*>")] private static partial Regex Tags();
    [GeneratedRegex("[ \t]+")] private static partial Regex Spaces();
    [GeneratedRegex(" *\n *")] private static partial Regex AroundNewline();
    [GeneratedRegex("\n{3,}")] private static partial Regex ManyNewlines();
}
