namespace IPop.Application.Chat.Mentions;

public static class MentionPlainText
{
    public static string Project(string content) => Project(content, int.MaxValue);

    /// A note card ("[note]{json}": cover, excerpt, accent) is never projected as text either (pins, saved, banners).
    public static string Project(string content, int maxLength)
        => content.StartsWith("[note]", StringComparison.Ordinal) ? "📄 Note" : ProjectText(content, maxLength);

    private static string ProjectText(string content, int maxLength)
    {
        // A poll's Content is JSON with its voter list: never project it as text (pins, saved, previews).
        if (PollVotes.IsPollLike(content)) return "📊 Poll";
        var segs = MentionParser.Parse(content);
        var sb = new System.Text.StringBuilder();
        foreach (var s in segs)
        {
            string chunk = s switch
            {
                MentionSegment.Text t => t.Value,
                MentionSegment.User u => "@" + u.Name,
                MentionSegment.All => "@all",
                MentionSegment.Project p => "@" + p.Name,
                MentionSegment.Task t => "@" + t.Title,
                _ => ""
            };
            sb.Append(chunk);
        }
        var result = sb.ToString();
        return result.Length <= maxLength ? result : result[..maxLength];
    }
}
