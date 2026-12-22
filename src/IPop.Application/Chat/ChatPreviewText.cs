using System.Text.Json.Nodes;
using IPop.Application.Chat.Mentions;
using IPop.Application.Links;

namespace IPop.Application.Chat;

/// The one line a notification (toast, bell row) shows for a chat message. A poll and a note card are stored as "[poll]{json}" / "[note]{json}": the
/// JSON (a poll's voters, a note's cover and excerpt) is never shown, only a short readable summary. Everything else is the mention-flattened text.
public static class ChatPreviewText
{
    public const int DefaultMax = 120;
    private const string ForwardedPrefix = "[forwarded]";
    private const string NotePrefix = "[note]";

    /// True for a poll or a note card (also a poll wearing the old "[forwarded]" prefix): content that is JSON, not text, and must be summarised.
    public static bool IsCard(string? content)
    {
        if (string.IsNullOrEmpty(content)) return false;
        var body = StripForwarded(content);
        return PollVotes.IsPoll(body) || body.StartsWith(NotePrefix, StringComparison.Ordinal);
    }

    /// "Poll: &lt;question&gt;" for a poll (just "Poll" when the question cannot be read), "Note: &lt;title&gt;" for a note card, else the plain text.
    /// A meeting link loses its passcode (this line is stored and leaves iPop as a toast).
    /// A question that mentions people reads as "@Name". Cut to <paramref name="max"/> characters with an ellipsis.
    public static string Notification(string? content, int max = DefaultMax)
    {
        if (string.IsNullOrEmpty(content)) return "";
        var body = StripForwarded(content);
        if (PollVotes.IsPoll(body)) return Cut(Label("Poll", Field(body[PollVotes.Prefix.Length..], "question")), max);
        if (body.StartsWith(NotePrefix, StringComparison.Ordinal)) return Cut(Label("Note", Field(body[NotePrefix.Length..], "title")), max);
        return MentionPlainText.Project(LinkPrivacy.WithoutMeetingPasscodes(content), max);
    }

    /// Older forwards put "[forwarded]" (and a blank) in front of the text; a forwarded poll is still a poll.
    private static string StripForwarded(string content)
    {
        if (!content.StartsWith(ForwardedPrefix, StringComparison.Ordinal)) return content;
        return content[ForwardedPrefix.Length..].TrimStart();
    }

    private static string Label(string what, string? text) => string.IsNullOrEmpty(text) ? what : $"{what}: {text}";

    /// One string property of the card's JSON (any case), blanks collapsed, mention markup flattened; null when absent or the JSON is unreadable.
    private static string? Field(string json, string name)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o) return null;
            foreach (var (key, value) in o)
                if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase) && value is JsonValue v && v.TryGetValue<string>(out var text))
                    return string.Join(' ', MentionPlainText.Project(LinkPrivacy.WithoutMeetingPasscodes(text)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
        catch (Exception) { /* not valid JSON, or nested too deep: the plain label is enough */ }
        return null;
    }

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..Math.Max(0, max - 1)].TrimEnd() + "…";
}
