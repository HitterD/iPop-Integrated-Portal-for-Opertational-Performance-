using IPop.Web.Services;

namespace IPop.Web.Components.Calls;

/// The meeting chat of the in-room view: links in messages, the enlarged picture and deleting. The panel is MeetingChatPanel.
public partial class MeetingRoomOverlay
{
    /// Chat text as plain-text runs and links. Only absolute http(s) URLs with a host become links (no javascript:,
    /// no relative paths); trailing punctuation stays text. Rendered by Razor, so nothing is ever parsed as HTML.
    public sealed record Segment(string Text, string? Href);

    private MeetingChatPanel? chatPanel;
    /// How many times a message was split into text and links (tests: re-renders must not add to it).
    internal int SegmentRuns => chatPanel?.SegmentRuns ?? 0;

    /// The picture that is enlarged over the video area.
    private Guid? chatImage;
    private void OpenImage(Guid id) => chatImage = id;
    private void SetImage(Guid? id) => chatImage = id;

    private async Task DeleteChatAsync(MeetingRoomState.ChatLine line)
    {
        if (!await AskDeleteAsync(Confirm, line, line.UserId == Rooms.MyId)) return;
        if (!await Rooms.DeleteChatAsync(line.Id)) ShowToast("The message couldn't be deleted. Try again.", "message-circle-warning");
    }

    internal static Task<bool> AskDeleteAsync(ConfirmService confirm, MeetingRoomState.ChatLine line, bool mine) =>
        confirm.AskAsync(mine ? "Delete this message?" : $"Delete {FirstName(line.Name)}’s message?",
            "It is removed for everyone, also from this meeting’s chat history.");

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
}
