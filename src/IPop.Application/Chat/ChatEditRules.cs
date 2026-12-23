namespace IPop.Application.Chat;

/// What a sender may edit: text they typed, or the caption of a photo/file. Shared by the server
/// check and the client's Edit menu so the two never disagree.
public static class ChatEditRules
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    /// <param name="editedAt">A caption emptied by an edit can be typed again; a file that was
    /// sent without one has nothing to edit.</param>
    public static bool IsEditable(string? type, string content, bool hasAttachments, DateTime? editedAt)
    {
        if (type is not (null or "" or "text")) return false;
        // Polls and note cards are data, not text their sender typed.
        if (PollVotes.IsPollLike(content) || content.StartsWith("[note]", StringComparison.Ordinal)) return false;
        if (!hasAttachments) return true;
        var caption = content.Trim();
        if (caption is "(voice)" or "[voice]") return false;
        return (caption.Length > 0 && caption != "(attachment)") || editedAt is not null;
    }
}
