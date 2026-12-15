using System.Text.RegularExpressions;

namespace IPop.Application.Notifier;

/// One chat event = one popup and one sound (BIGIS 71). A chat message can reach the Notifier twice: as the chat
/// toast ("desktopToast") and as a notification of its own (an @mention, an emergency), or the same toast can be
/// sent again by a retry. They carry different tags and ids, so the app asks this gate before showing either.
/// Same message (the toast's message id = the notification's ?jump=) within <see cref="Window"/> → shown once.
/// Two emergencies for one room within the window are the same alarm even when only one side knows the message id.
/// Different messages in the same room are never merged here (the toast's own tag already replaces the older one).
public sealed class ChatAlertGate(Func<DateTime>? clock = null)
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

    private readonly Func<DateTime> now = clock ?? (() => DateTime.UtcNow);
    private readonly List<(DateTime At, string Room, Guid? Message, bool Alarm)> recent = [];

    /// True: show it. False: the same event was already shown a moment ago.
    /// <paramref name="alarm"/> is an emergency (it breaks through everything, so two copies are never wanted).
    public bool Allow(string? url, Guid? messageId, bool alarm)
    {
        if (RoomOf(url) is not { } room) return true;
        var t = now();
        recent.RemoveAll(r => t - r.At > Window);
        foreach (var r in recent)
        {
            if (r.Room != room) continue;
            var sameMessage = r.Message is { } a && messageId is { } b && a == b;
            if (sameMessage || (alarm && r.Alarm && (r.Message is null || messageId is null))) return false;
        }
        recent.Add((t, room, messageId, alarm));
        return true;
    }

    private static readonly Regex Room = new(@"^/chat/([0-9a-fA-F-]{36})(?:[?#/]|$)", RegexOptions.Compiled);
    private static readonly Regex Jump = new(@"[?&]jump=([0-9a-fA-F-]{36})", RegexOptions.Compiled);

    /// "/chat/{room}" or "/chat/{room}?jump={message}" → the room id (lower case); anything else → null.
    public static string? RoomOf(string? url) =>
        url is not null && Room.Match(url) is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : null;

    /// The message a mention notification points at ("?jump=…"), when it has one.
    public static Guid? MessageOf(string? url) =>
        url is not null && Jump.Match(url) is { Success: true } m && Guid.TryParse(m.Groups[1].Value, out var id) ? id : null;
}
