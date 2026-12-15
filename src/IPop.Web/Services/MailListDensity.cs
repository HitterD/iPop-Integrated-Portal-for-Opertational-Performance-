namespace IPop.Web.Services;

/// Mail list density (Mail settings): Compact = 2 lines (sender + date / subject — preview), the default;
/// Comfortable = 3 lines (sender + date / subject / preview). Saved per user per device.
public static class MailListDensity
{
    public const string Key = "ipop.mail.density";
    public const string Compact = "compact";
    public const string Comfortable = "comfortable";

    public static string Parse(string? stored) => stored == Comfortable ? Comfortable : Compact;
}

/// What a quick reply or "Open full editor" carries: the message replied to, the typed text, the mode, attachments.
public enum MailReplyMode { Reply, ReplyAll, Forward }

/// What the inline composer hands over to send (or to open in the full editor). To / Cc / Bcc are the people as the
/// composer shows them after the person edited the chips; null means "work it out from the mode" (older callers).
public sealed record MailReplyStart(MailDetail Target, string Text, bool All, IReadOnlyList<MailAttachment> Attachments)
{
    public MailReplyMode Mode { get; init; } = All ? MailReplyMode.ReplyAll : MailReplyMode.Reply;
    public IReadOnlyList<MemberSearchRow>? To { get; init; }
    public IReadOnlyList<MemberSearchRow>? Cc { get; init; }
    public IReadOnlyList<MemberSearchRow>? Bcc { get; init; }
    /// Forward only: the original files that go along (the person may have removed some).
    public IReadOnlyList<MailAttachment>? ForwardFiles { get; init; }
}
