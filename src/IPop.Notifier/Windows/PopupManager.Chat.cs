using IPop.Notifier.Core;

namespace IPop.Notifier.Windows;

/// Chat popups (BIGIS #162): ONE card for the newest chat; the other conversations that wait for attention are folded
/// into "+N other chats" inside it (expand: Open chat / Mark as read per chat). The card closes itself after a few
/// seconds (the page pauses that on hover / reply), and goes away when the room is read somewhere else ("chatRead").
/// Everything stays unread in the Inbox when a card goes away on its own.
public sealed partial class PopupManager
{
    /// ~8 s, like the web banner's order of magnitude; the page owns the countdown and pauses it.
    public const int ChatAutoHideMs = 8000;
    private NoticeWindow? chatCard;
    private readonly ChatStack<Notice> chats = new(n => n.TargetUrl, IsEmergency, n => n.At);

    private static bool IsEmergency(Notice n) => n.EventType == "chat.emergency";
    /// Emergencies never close themselves.
    private static int AutoHideFor(Notice n) => IsEmergency(n) ? 0 : ChatAutoHideMs;

    /// A Needs action chat message that came as a "desktopToast" (a leader's / VIP's chat, an emergency): the chat card.
    /// The next message of the same conversation refreshes the card; another conversation waits behind "+N other chats"
    /// (or, when nobody is typing in the card, takes its place and the previous one folds into the summary).
    public void ShowChat(Notice n)
    {
        // A chat toast carries no flag and the card would read the room: unknown = show no content.
        n = n.Shielded(state.HideContent != false);
        var s = settings.Effective(DateTime.UtcNow);
        var held = Held(n, s);
        if (s.Popups != "on" && !s.UrgentBreaksThrough) return; // the toast path holds it; the Inbox has it anyway
        if (OtherWindowOfRoom(n) is { } own)
        {
            own.Update(n);
            if (!held) Sounds.Play(Sounds.For(n), s);
            return;
        }
        if (chatCard is { IsDisposed: false } card)
        {
            ApplyToCard(card, n);
            if (!held) Sounds.Play(Sounds.For(n), s);
            return;
        }
        ShowWindow(n, s, held, chat: true);
    }

    /// A window of this conversation that is not the tracked card (one the person opened by hand): the new message
    /// refreshes that window, it never becomes a second, automatic card of the same conversation.
    private NoticeWindow? OtherWindowOfRoom(Notice n) =>
        n.TargetUrl is { } url
            ? open.FirstOrDefault(w => !w.IsDisposed && w != chatCard && w.Notice.Module == "chat" && w.Notice.TargetUrl == url)
            : null;

    /// A chat reaches the card that is already up (ChatStack decides: refresh, fold behind it, or take its place).
    private void ApplyToCard(NoticeWindow card, Notice n)
    {
        // A card the person opened by hand counts like one being replied to: no other chat takes its place.
        var outcome = chats.Incoming(n, card.Replying || card.Manual);
        if (outcome != ChatIncoming.Fold) card.SetAutoHide(AutoHideFor(n));
        if (outcome != ChatIncoming.Fold) card.Update(n);
        card.SetOthers(chats.Others);
    }

    /// The next queued notification takes a free stack place. A queued chat is treated like a live one: it becomes the
    /// tracked chat card (auto-hide, "+N other chats") or, when a card is already up, follows the same priority rules
    /// (an emergency still takes an ordinary card; otherwise it folds into the summary).
    private void OpenWaiting(NotifierSettings s)
    {
        var n = waiting.Dequeue();
        if (n.Module != "chat") { Open(n, s with { Style = "stack" }, minimized: false); return; }
        if (OtherWindowOfRoom(n) is { } own) { own.Update(n); return; }
        if (chatCard is { IsDisposed: false } card) { ApplyToCard(card, n); return; }
        Open(n, s with { Style = "stack" }, minimized: false, chat: true);
    }

    /// Called by Open for a chat card: remembered as THE card, with its auto-hide and the "+N other chats" it carries.
    private void TrackChatCard(NoticeWindow w)
    {
        chatCard = w;
        chats.Track(w.Notice);
        w.SetAutoHide(AutoHideFor(w.Notice));
        w.SetOthers(chats.Others);
        w.ChatDropped += (_, url) => DropOther(url);
    }

    /// The screen style changed: the card is opened again (the other chats stay).
    private void ForgetChatCard() { chatCard = null; chats.ForgetCard(); }

    /// "Open chat" / "Mark as read" on one of the other chats: it leaves the summary.
    private void DropOther(string url)
    {
        if (chats.Drop(url) && chatCard is { IsDisposed: false } c) c.SetOthers(chats.Others);
    }

    private void ChatCardActed(NoticeWindow w, string action)
    {
        if (w == chatCard && action is "read" or "reply" or "open") chats.PromoteNext = true;
    }

    /// The card is gone. Acted on (read / reply / open) → the next waiting chat takes its place (no extra sound);
    /// closed or timed out → the others stay unread in the Inbox and leave the screen with it.
    private void ChatCardClosed(NoticeWindow w, NotifierSettings s)
    {
        if (w != chatCard) return;
        chatCard = null;
        if (chats.Closed(n => !Held(n, s)) is { } next) Open(next, s, minimized: false, chat: true);
    }

    /// "chatRead" (the room was read on the web / phone / here): its card, other-chat row, queued popup and Windows
    /// toast go. A card where the person is typing a reply is left alone (nothing they typed is lost).
    public void ChatRead(string roomId)
    {
        bool Is(Notice n) => Toasts.RoomOf(n.TargetUrl) is { } r && string.Equals(r, roomId, StringComparison.OrdinalIgnoreCase);
        var folded = chats.RemoveWhere(Is);
        if (waiting.Any(Is))
        {
            var keep = waiting.Where(n => !Is(n)).ToList();
            waiting.Clear();
            foreach (var n in keep) waiting.Enqueue(n);
        }
        foreach (var w in open.Where(w => !w.IsDisposed && w.Notice.Module == "chat" && Is(w.Notice) && !w.Replying && !w.Manual).ToList())
        {
            if (w == chatCard) chats.PromoteNext = true;
            w.Close();
        }
        if (folded && chatCard is { IsDisposed: false } c) c.SetOthers(chats.Others);
        UpdateMore();
        CountChanged?.Invoke();
    }

    private void ResetChat() { chatCard = null; chats.Reset(); }
}
