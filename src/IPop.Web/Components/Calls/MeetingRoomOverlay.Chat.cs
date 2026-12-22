using IPop.Web.Services;
using Microsoft.AspNetCore.Components.Web;

namespace IPop.Web.Components.Calls;

/// The meeting chat of the in-room view: links in messages and sending.
public partial class MeetingRoomOverlay
{
    /// Chat text as plain-text runs and links. Only absolute http(s) URLs with a host become links (no javascript:,
    /// no relative paths); trailing punctuation stays text. Rendered by Razor, so nothing is ever parsed as HTML.
    public sealed record Segment(string Text, string? Href);

    /// Link runs per chat message id: split once, so the 1 s countdown tick does not re-run the URL regex over the
    /// whole history (up to 500 lines). Cleared when the room changes; message ids never repeat.
    private readonly Dictionary<Guid, IReadOnlyList<Segment>> segmentCache = [];
    private string? segmentRoom;
    /// How many times a message was split (tests: re-renders must not add to it).
    internal int SegmentRuns { get; private set; }

    private IReadOnlyList<Segment> SegmentsOf(MeetingRoomState.ChatLine line)
    {
        if (segmentRoom != Rooms.Room?.Key) { segmentCache.Clear(); segmentRoom = Rooms.Room?.Key; }
        if (segmentCache.TryGetValue(line.Id, out var cached)) return cached;
        SegmentRuns++;
        return segmentCache[line.Id] = Segments(line.Text);
    }

    private static readonly System.Text.RegularExpressions.Regex UrlRx =
        new(@"https?://[^\s<>""']+", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static IReadOnlyList<Segment> Segments(string text)
    {
        var list = new List<Segment>();
        var pending = new System.Text.StringBuilder();
        var at = 0;
        foreach (System.Text.RegularExpressions.Match m in UrlRx.Matches(text))
        {
            if (m.Index < at) continue;
            var raw = m.Value.TrimEnd('.', ',', ';', ':', '!', '?', '\'', '"', ']', '}', '>');
            while (raw.EndsWith(')') && raw.Count(c => c == ')') > raw.Count(c => c == '(')) raw = raw[..^1];
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                && !string.IsNullOrEmpty(uri.Host))
            {
                pending.Append(text, at, m.Index - at);
                if (pending.Length > 0) { list.Add(new(pending.ToString(), null)); pending.Clear(); }
                list.Add(new(raw, uri.AbsoluteUri));
                at = m.Index + raw.Length;
            }
        }
        pending.Append(text, at, text.Length - at);
        if (pending.Length > 0) list.Add(new(pending.ToString(), null));
        return list;
    }

    private async Task ComposerKeyAsync(KeyboardEventArgs e)
    {
        if (e.Key == "Enter" && !e.ShiftKey && !e.IsComposing) await SendAsync();
    }

    private void PickEmoji(string emoji)
    {
        if (draft.Length + emoji.Length <= MeetingRoomState.ChatMaxLength) draft += emoji;
        emojiOpen = false;
    }

    private async Task SendAsync()
    {
        if (sending || string.IsNullOrWhiteSpace(draft)) return;
        sending = true;
        var text = draft;
        try
        {
            var err = await Rooms.SendChatAsync(text);
            if (err is null) { if (draft == text) draft = ""; return; }
            ShowToast(err switch
            {
                "rate_limited" => "Slow down — you're sending messages too fast.",
                "too_long" => $"Messages can be at most {MeetingRoomState.ChatMaxLength} characters.",
                "no_booking" => "This booking has ended, so the chat is closed.",
                "not_in_room" or "forbidden" => "You can't send messages in this room right now.",
                "empty" => "Type a message first.",
                _ => "Could not send the message. Try again.",
            }, "message-circle-warning");
        }
        finally { sending = false; }
    }
}
