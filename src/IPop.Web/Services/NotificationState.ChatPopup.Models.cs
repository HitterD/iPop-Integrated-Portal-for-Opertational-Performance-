using IPop.Application.Chat;
using IPop.Application.Chat.Mentions;
using IPop.Application.Notifications;

namespace IPop.Web.Services;

/// <summary>One unread message row rendered inside the active chat popup card.</summary>
public sealed record ChatPopupMessage(
    Guid Id,
    string SenderName,
    string Text,
    DateTime At,
    bool IsMention = false,
    bool IsEmergency = false,
    bool IsSynthetic = false);

/// <summary>Outcome of an inline reply sent directly from a chat popup card.</summary>
public sealed record ChatPopupReplyResult(bool Success, string? ErrorMessage = null);

/// <summary>What Snooze did to the room mute on the server.</summary>
public enum ChatPopupSnooze { Muted, KeptLongerMute, MuteFailed }

/// <summary>Per-room state backing the bottom-right chat popup stack.</summary>
public sealed class ChatPopupRoom(
    Guid roomId,
    string roomName,
    bool isGroup,
    string targetUrl,
    DateTime lastActivityAt,
    DateTime lastActivityUtc)
{
    public Guid RoomId { get; } = roomId;
    public string RoomName { get; set; } = roomName;
    public bool IsGroup { get; set; } = isGroup;
    public string TargetUrl { get; set; } = targetUrl;
    public bool IsEmergency { get; set; }
    public bool HasMention { get; set; }
    public DateTime LastActivityAt { get; set; } = lastActivityAt;
    public DateTime LastActivityUtc { get; set; } = lastActivityUtc;
    public int TotalUnreadCount { get; set; }
    public Guid? LatestNotificationRequestId { get; set; }
    public List<ChatPopupMessage> Messages { get; } = [];
    public HashSet<Guid> NotificationRequestIds { get; } = [];
    /// The room list has counted this conversation as unread (a thread mention never does).
    public bool SawRoomUnread { get; set; }
    /// Read elsewhere while a reply was half typed: closed once that reply is sent or cancelled.
    public bool ReadElsewhere { get; set; }

    public IReadOnlyList<ChatPopupMessage> VisibleMessages
        => Messages.Count <= NotificationState.ChatPopupMaxVisibleMessages
            ? Messages
            : Messages.GetRange(Messages.Count - NotificationState.ChatPopupMaxVisibleMessages, NotificationState.ChatPopupMaxVisibleMessages);

    public int OverflowUnreadCount
        => Math.Max(0, Math.Max(TotalUnreadCount, Messages.Count) - VisibleMessages.Count);
}

public partial class NotificationState
{
    public const int ChatPopupMaxVisibleMessages = 3;

    internal static bool IsChatEventType(string? eventType)
    {
        var e = eventType ?? "";
        return e.Equals("chat", StringComparison.OrdinalIgnoreCase)
               || e.StartsWith("chat.", StringComparison.OrdinalIgnoreCase);
    }

    internal static Guid? TryExtractChatRoomId(string? targetUrl)
    {
        if (string.IsNullOrWhiteSpace(targetUrl)) return null;
        var path = targetUrl.Split('?', '#')[0].Trim('/');
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && parts[0].Equals("chat", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(parts[1], out var roomId) && roomId != Guid.Empty)
        {
            return roomId;
        }
        return null;
    }

    internal static Guid? TryExtractJumpMessageId(string? targetUrl)
    {
        if (string.IsNullOrWhiteSpace(targetUrl)) return null;
        var qIdx = targetUrl.IndexOf('?');
        if (qIdx < 0) return null;
        var query = targetUrl[(qIdx + 1)..].Split('#')[0];
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv.Length == 2 && kv[0].Equals("jump", StringComparison.OrdinalIgnoreCase)
                && Guid.TryParse(Uri.UnescapeDataString(kv[1]), out var msgId) && msgId != Guid.Empty)
            {
                return msgId;
            }
        }
        return null;
    }

    internal static bool IsViewingChatRoom(Guid roomId, string? currentPath, Guid? activeRoomId, bool tabFocused, bool? messageIsActiveRoom = null)
    {
        if (roomId == Guid.Empty || !tabFocused || !IsChatRoomPath(currentPath ?? "", roomId))
            return false;
        if (activeRoomId.HasValue)
            return activeRoomId.Value == roomId && (messageIsActiveRoom ?? true);
        return messageIsActiveRoom == true;
    }

    internal static IReadOnlyList<ChatPopupMessage> SelectUnreadOtherMessages(
        IReadOnlyList<MessageDto> messages,
        Guid? currentUserId,
        int unreadCount)
    {
        if (unreadCount <= 0) return [];
        return messages
            .Where(m => !m.IsDeleted
                        && !string.Equals(m.Type, "system", StringComparison.OrdinalIgnoreCase)
                        && m.ThreadParentId is null
                        && !ChatIdentity.IsOwn(m, currentUserId))
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .TakeLast(unreadCount)
            .Select(m => new ChatPopupMessage(
                m.Id,
                string.IsNullOrWhiteSpace(m.SenderName) ? "User" : m.SenderName,
                FormatChatPopupPreview(m),
                m.CreatedAt.Kind == DateTimeKind.Utc ? m.CreatedAt.ToLocalTime() : m.CreatedAt,
                IsEmergency: string.Equals(m.Type, "emergency", StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    /// What a chat card may show of a text: passcodes and passwords hidden, as in the lists. Done once, when the card's
    /// message is made, on the whole text: a cut or a split made first could leave half a value, or take the name from it.
    private static string PopupText(string? content) =>
        MentionPlainText.Project(PasscodeMask.Body(MentionPlainText.Project(content ?? "")), 140);

    internal static string FormatChatPopupPreview(MessageDto msg)
    {
        var preview = PopupText(msg.Content);
        if (!string.IsNullOrWhiteSpace(preview)) return preview;
        if (msg.Attachments.Count > 1) return $"Sent {msg.Attachments.Count} attachments";
        if (msg.Attachments.Count == 1)
        {
            var fileName = msg.Attachments[0].FileName;
            return string.IsNullOrWhiteSpace(fileName) ? "Sent an attachment" : $"Sent {fileName}";
        }
        return "New message";
    }

    internal static string ExtractRoomNameFromTitle(string? title)
    {
        var t = (title ?? "").Trim();
        if (t.StartsWith("Mention in ", StringComparison.OrdinalIgnoreCase)) t = t[11..].Trim();
        else if (t.StartsWith("EMERGENCY in ", StringComparison.OrdinalIgnoreCase)) t = t[13..].Trim();
        return string.IsNullOrWhiteSpace(t) ? "Chat" : t;
    }

    internal static (string SenderName, string Text) ParseDeliverySenderAndText(string? body, string fallbackSender)
    {
        var clean = PopupText(body).Trim();
        if (string.IsNullOrWhiteSpace(clean))
            return (fallbackSender, "New message");

        var sep = clean.IndexOf(": ", StringComparison.Ordinal);
        if (sep > 0 && sep < 40 && !clean[..sep].Contains("://", StringComparison.Ordinal))
        {
            var sender = clean[..sep].Trim();
            var text = clean[(sep + 2)..].Trim();
            if (!string.IsNullOrEmpty(sender) && !string.IsNullOrEmpty(text))
                return (sender, text);
        }
        return (fallbackSender, clean);
    }

    public static string RoomInitials(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "CH";
        var chars = name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => char.IsLetterOrDigit(w[0]))
            .Select(w => char.ToUpperInvariant(w[0]))
            .Take(2)
            .ToArray();
        return chars.Length > 0 ? new string(chars) : "CH";
    }
}
