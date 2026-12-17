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
    private const int MaxOtherChats = 20;
    private NoticeWindow? chatCard;
    private readonly List<Notice> otherChats = [];
    /// The card was acted on (read / replied / opened): the next waiting chat becomes the card.
    private bool promoteNext;

    private static bool IsEmergency(Notice n) => n.EventType == "chat.emergency";
    /// Emergencies never close themselves.
    private static int AutoHideFor(Notice n) => IsEmergency(n) ? 0 : ChatAutoHideMs;

    /// A Needs action chat message that came as a "desktopToast" (a leader's / VIP's chat, an emergency): the chat card.
    /// The next message of the same conversation refreshes the card; another conversation waits behind "+N other chats"
    /// (or, when nobody is typing in the card, takes its place and the previous one folds into the summary).
    public void ShowChat(Notice n)
    {
        var s = settings.Effective(DateTime.UtcNow);
        var held = Held(n, s);
        if (s.Popups != "on" && !s.UrgentBreaksThrough) return; // the toast path holds it; the Inbox has it anyway
        if (chatCard is { IsDisposed: false } card)
        {
            if (card.Notice.TargetUrl == n.TargetUrl)
            {
                card.SetAutoHide(AutoHideFor(n));
                card.Update(n);
            }
            else
            {
                otherChats.RemoveAll(o => o.TargetUrl == n.TargetUrl);
                // The card stays while the person types in it, or when it is an emergency and this is not.
                if (card.Replying || (IsEmergency(card.Notice) && !IsEmergency(n))) AddOther(n);
                else { AddOther(card.Notice); card.SetAutoHide(AutoHideFor(n)); card.Update(n); }
                card.SetOthers(otherChats);
            }
            if (!held) Sounds.Play(Sounds.For(n), s);
            return;
        }
        ShowWindow(n, s, held, chat: true);
    }

    /// The next queued notification takes a free stack place. A queued chat becomes the tracked chat card (auto-hide,
    /// "+N other chats"); when a chat card is already up it folds into that card's summary instead of a second card.
    private void OpenWaiting(NotifierSettings s)
    {
        var n = waiting.Dequeue();
        if (n.Module != "chat") { Open(n, s with { Style = "stack" }, minimized: false); return; }
        if (chatCard is { IsDisposed: false } card) { AddOther(n); card.SetOthers(otherChats); return; }
        Open(n, s with { Style = "stack" }, minimized: false, chat: true);
    }

    private void AddOther(Notice n)
    {
        otherChats.RemoveAll(o => o.TargetUrl == n.TargetUrl);
        otherChats.Insert(0, n);
        if (otherChats.Count > MaxOtherChats) otherChats.RemoveRange(MaxOtherChats, otherChats.Count - MaxOtherChats);
    }

    /// Called by Open for a chat card: remembered as THE card, with its auto-hide and the "+N other chats" it carries.
    private void TrackChatCard(NoticeWindow w)
    {
        chatCard = w;
        w.SetAutoHide(AutoHideFor(w.Notice));
        w.SetOthers(otherChats);
        w.ChatDropped += (_, url) => DropOther(url);
    }

    /// "Open chat" / "Mark as read" on one of the other chats: it leaves the summary.
    private void DropOther(string url)
    {
        if (otherChats.RemoveAll(o => o.TargetUrl == url) > 0 && chatCard is { IsDisposed: false } c) c.SetOthers(otherChats);
    }

    private void ChatCardActed(NoticeWindow w, string action)
    {
        if (w == chatCard && action is "read" or "reply" or "open") promoteNext = true;
    }

    /// The card is gone. Acted on (read / reply / open) → the next waiting chat takes its place (no extra sound);
    /// closed or timed out → the others stay unread in the Inbox and leave the screen with it.
    private void ChatCardClosed(NoticeWindow w, NotifierSettings s)
    {
        if (w != chatCard) return;
        chatCard = null;
        var promote = promoteNext;
        promoteNext = false;
        if (promote && otherChats.Count > 0 && !Held(otherChats[0], s))
        {
            var next = otherChats[0];
            otherChats.RemoveAt(0);
            Open(next, s, minimized: false, chat: true);
        }
        else otherChats.Clear();
    }

    /// "chatRead" (the room was read on the web / phone / here): its card, other-chat row, queued popup and Windows
    /// toast go. A card where the person is typing a reply is left alone (nothing they typed is lost).
    public void ChatRead(string roomId)
    {
        bool Is(Notice n) => Toasts.RoomOf(n.TargetUrl) is { } r && string.Equals(r, roomId, StringComparison.OrdinalIgnoreCase);
        var folded = otherChats.RemoveAll(Is) > 0;
        if (waiting.Any(Is))
        {
            var keep = waiting.Where(n => !Is(n)).ToList();
            waiting.Clear();
            foreach (var n in keep) waiting.Enqueue(n);
        }
        foreach (var w in open.Where(w => !w.IsDisposed && w.Notice.Module == "chat" && Is(w.Notice) && !w.Replying).ToList())
        {
            if (w == chatCard) promoteNext = true;
            w.Close();
        }
        if (folded && chatCard is { IsDisposed: false } c) c.SetOthers(otherChats);
        UpdateMore();
        CountChanged?.Invoke();
    }

    private void ResetChat() { chatCard = null; promoteNext = false; otherChats.Clear(); }
}
