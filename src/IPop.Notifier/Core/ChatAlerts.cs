using IPop.Application.Notifier;

namespace IPop.Notifier.Core;

/// What this PC already alerted. A notification has its own id, but a chat has ONE inbox row that keeps its id and moves
/// forward with every new message (server: ChatHistoryNotifications), so for a chat the time counts, per room. A live
/// chat toast counts too: it carries no row id. Pure, no Windows parts (compiled into IPop.Tests).
public static class ChatAlerts
{
    private const int MaxRooms = 500;

    /// The room of a conversation's row; null for everything else (mentions and emergencies have a row of their own).
    private static string? RoomOfRow(string? eventType, string? targetUrl) =>
        eventType == "chat.message" ? ChatAlertGate.RoomOf(targetUrl) : null;

    /// <paramref name="chats"/>: room id → server time up to which its messages were alerted.
    public static bool Shown(ICollection<Guid> shown, IReadOnlyDictionary<string, DateTime> chats, Guid id, string? eventType, string? targetUrl, DateTime at) =>
        RoomOfRow(eventType, targetUrl) is { } room ? chats.TryGetValue(room, out var until) && SyncRow.Utc(at) <= until : shown.Contains(id);

    public static void MarkShown(ICollection<Guid> shown, Dictionary<string, DateTime> chats, Guid id, string? eventType, string? targetUrl, DateTime at)
    {
        if (RoomOfRow(eventType, targetUrl) is null) shown.Add(id);
        else MarkRoom(chats, targetUrl, at);
    }

    /// The open pop-up that already shows this missed message's chat, so it does not get a second one. null = open its own.
    public static T? OpenPopupOf<T>(IEnumerable<T> open, Func<T, (string Module, string? TargetUrl)> of, string? eventType, string? targetUrl) where T : class =>
        eventType == "chat.message" && targetUrl is not null ? open.FirstOrDefault(w => of(w) == ("chat", targetUrl)) : null;

    /// Only forward: an older message never makes a newer one new again.
    public static void MarkRoom(Dictionary<string, DateTime> chats, string? targetUrl, DateTime at)
    {
        if (ChatAlertGate.RoomOf(targetUrl) is not { } room) return;
        at = SyncRow.Utc(at);
        if (chats.TryGetValue(room, out var until) && until >= at) return;
        chats[room] = at;
        if (chats.Count > MaxRooms) chats.Remove(chats.MinBy(c => c.Value).Key);
    }
}
