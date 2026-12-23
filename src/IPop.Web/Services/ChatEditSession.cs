using System.Net;
using IPop.Application.Chat;
using IPop.Application.Chat.Mentions;

namespace IPop.Web.Services;

public enum ChatEditFailure { None, Retry, Permanent }

/// One message being edited in the main composer. It also holds the draft the composer had, which
/// comes back when the edit ends.
public sealed class ChatEditSession(MessageDto message, string originalText, List<MentionSegment> originalMentions,
    string draftText, List<MentionSegment> draftMentions)
{
    public MessageDto Message { get; } = message;
    public string OriginalText { get; } = originalText;
    public List<MentionSegment> OriginalMentions { get; } = originalMentions;
    public string DraftText { get; } = draftText;
    public List<MentionSegment> DraftMentions { get; } = draftMentions;
    public bool Busy { get; set; }
    public ChatEditFailure Failure { get; set; }

    public bool IsThreadReply => Message.ThreadParentId is not null;
    private bool HasAttachments => Message.Attachments.Count > 0;

    public string Title => IsThreadReply ? "Editing reply in thread" : HasAttachments ? "Editing caption" : "Editing message";
    public string Placeholder => HasAttachments ? "Add a caption" : "Edit your message";

    public bool IsDirty(string text) => text.Trim() != OriginalText.Trim();

    /// <paramref name="wire"/> is what would be sent (mentions as tokens), which the length limit counts.
    public bool CanSave(string text, string wire)
        => !Busy && wire.Length <= ChatState.MaxMessageLength && (!string.IsNullOrWhiteSpace(text) || HasAttachments);

    /// A refusal that will be the same next time gets no "Try again".
    public static ChatEditFailure Classify(HttpStatusCode status, string? error)
        => status == HttpStatusCode.Forbidden
           || error is "edit_window_expired" or "not_editable" or "message_deleted" or "message_not_found" or "forbidden"
            ? ChatEditFailure.Permanent
            : ChatEditFailure.Retry;
}
