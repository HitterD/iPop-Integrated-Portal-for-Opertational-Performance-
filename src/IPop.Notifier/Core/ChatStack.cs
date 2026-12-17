namespace IPop.Notifier.Core;

/// What a chat message does to the one chat card that is already on screen.
public enum ChatIncoming
{
    /// Same conversation: the card shows the new message.
    Refresh,
    /// Another conversation waits behind "+N other chats"; the card stays.
    Fold,
    /// Another conversation takes the card; the old one folds into "+N other chats".
    Replace,
}

/// The chat popup's data rules (BIGIS #162), without any window: ONE card (the newest chat) plus the other chats that
/// wait behind it, newest first. The card stays while the person types in it or when it is an emergency; an emergency
/// replaces an ordinary card. Pure, no Windows parts (compiled into IPop.Tests).
public sealed class ChatStack<T>(Func<T, string?> url, Func<T, bool> emergency, Func<T, DateTime> at, int maxOthers = 20) where T : class
{
    private readonly List<T> others = [];
    /// The chat shown on the card (null = no card).
    public T? Card { get; private set; }
    /// The other chats, newest first.
    public IReadOnlyList<T> Others => others;
    /// The card was acted on (read / replied / opened): when it closes, the next waiting chat takes its place.
    public bool PromoteNext { get; set; }

    /// A card opened for this chat (it can no longer also be one of the others).
    public void Track(T card)
    {
        Card = card;
        others.RemoveAll(o => url(o) == url(card));
    }

    /// The card is gone but the others stay (the screen style changed and the card is opened again).
    public void ForgetCard() { Card = null; PromoteNext = false; }

    public void Reset() { ForgetCard(); others.Clear(); }

    /// A chat message arrives while a card is up. Same conversation → refresh; otherwise the newcomer waits behind the
    /// card while the card is being replied to or is itself an emergency (an emergency is never pushed aside, not even
    /// by another one), and takes the card in every other case (an emergency always takes an ordinary card).
    public ChatIncoming Incoming(T n, bool cardReplying)
    {
        if (Card is null) throw new InvalidOperationException("No chat card");
        if (url(Card) == url(n)) { Card = n; return ChatIncoming.Refresh; }
        others.RemoveAll(o => url(o) == url(n));
        if (cardReplying || emergency(Card)) { Add(n); return ChatIncoming.Fold; }
        Add(Card);
        Card = n;
        return ChatIncoming.Replace;
    }

    /// One more waiting chat, one per conversation, newest first (by its time, not by when it was folded in).
    public void Add(T n)
    {
        others.RemoveAll(o => url(o) == url(n));
        var i = others.FindIndex(o => at(o) <= at(n));
        if (i < 0) others.Add(n); else others.Insert(i, n);
        if (others.Count > maxOthers) others.RemoveRange(maxOthers, others.Count - maxOthers);
    }

    /// "Open chat" / "Mark as read" on one of the others, or a chat read elsewhere.
    public bool Drop(string? chatUrl) => others.RemoveAll(o => url(o) == chatUrl) > 0;
    public bool RemoveWhere(Func<T, bool> match) => others.RemoveAll(o => match(o)) > 0;

    /// The card closed. An emergency never drops out of sight: a waiting emergency takes the card next, even when the
    /// card was closed without acting (X). Otherwise, when the card was acted on and the next waiting chat may open,
    /// that chat is returned (and leaves the others); in every other case the others go with the card (they stay unread
    /// in the Inbox). Closed without acting, the ordinary chats leave with the card but waiting emergencies stay.
    public T? Closed(Func<T, bool> mayOpen)
    {
        var promote = PromoteNext;
        Card = null; PromoteNext = false;
        var i = others.FindIndex(o => emergency(o));
        if (i < 0 && promote && others.Count > 0) i = 0;
        if (i >= 0 && mayOpen(others[i]))
        {
            var next = others[i];
            others.RemoveAt(i);
            if (!promote) others.RemoveAll(o => !emergency(o));
            return next;
        }
        others.Clear();
        return null;
    }
}
