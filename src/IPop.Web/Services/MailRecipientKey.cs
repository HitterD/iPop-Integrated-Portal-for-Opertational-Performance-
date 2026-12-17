namespace IPop.Web.Services;

/// How the New Message window tells recipients apart (office privacy rule: the NIK is not a key the client builds on).
/// A chip is identified by the user id (dedupe, "is it me"); its photo comes from PhotoId. The mail API takes user ids in
/// To/Cc/Bcc (PR #96), so <see cref="ToRequest"/> sends the id; the NIK is only a fallback for a row that has no id yet.
public static class MailRecipientKey
{
    /// The chip's identity: the user id when known, else (rows built from a bare NIK, until Directory fills them in) the NIK.
    public static string Identity(MemberSearchRow r) => r.UserId is { } id ? id.ToString("N") : "nik:" + (r.Nik ?? "").Trim().ToUpperInvariant();

    /// The same person: by user id when both have one (a row from a mailto: link and one from the picker are one person even if
    /// their NIKs differ or are empty), otherwise by a NIK both rows still carry.
    public static bool Same(MemberSearchRow a, MemberSearchRow b)
        => a.UserId is { } x && b.UserId is { } y
            ? x == y
            : !string.IsNullOrWhiteSpace(a.Nik) && string.Equals(a.Nik, b.Nik, StringComparison.OrdinalIgnoreCase);

    /// The key the compose / send / draft request addresses this person by: the user id (Guid string), else the NIK of a row
    /// that has no id yet (the server accepts both).
    public static string ToRequest(MemberSearchRow r) => r.UserId is { } id ? id.ToString() : r.Nik;

    /// Meeting invites: the Calendar API takes user ids (attendeeIds) as well as NIKs; the composer sorts the strings.
    public static string ToMeetingAttendee(MemberSearchRow r) => r.UserId is { } id ? id.ToString() : r.Nik;

    /// The avatar photo of a chip: /api/photos/{PhotoId}; null shows the initials.
    public static string? PhotoUrl(Uri? baseAddress, string? photoId)
        => string.IsNullOrEmpty(photoId) ? null : new Uri(baseAddress ?? new Uri("http://localhost/"), $"/api/photos/{Uri.EscapeDataString(photoId)}").ToString();
}
