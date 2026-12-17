namespace IPop.Web.Services;

/// How the New Message window tells recipients apart (office privacy rule: the NIK is not a key the client builds on).
/// A chip is identified by the user id (dedupe, "is it me"); its photo comes from PhotoId. The one place that knows which
/// key the compose request takes TODAY is <see cref="ToRequest"/>: swap it when the mail API accepts user ids.
public static class MailRecipientKey
{
    /// The chip's identity: the user id when known, else (rows built from a bare NIK, until Directory fills them in) the NIK.
    public static string Identity(MemberSearchRow r) => r.UserId is { } id ? id.ToString("N") : "nik:" + (r.Nik ?? "").Trim().ToUpperInvariant();

    /// The same person: by user id when both have one, otherwise by the NIK both rows still carry.
    public static bool Same(MemberSearchRow a, MemberSearchRow b)
        => a.UserId is { } x && b.UserId is { } y
            ? x == y
            : string.Equals(a.Nik, b.Nik, StringComparison.OrdinalIgnoreCase);

    /// The key the compose / send request addresses this person by. Today the API takes NIKs (To, Cc, Bcc, meeting attendees).
    public static string ToRequest(MemberSearchRow r) => r.Nik;

    /// The avatar photo of a chip: /api/photos/{PhotoId}; null shows the initials.
    public static string? PhotoUrl(Uri? baseAddress, string? photoId)
        => string.IsNullOrEmpty(photoId) ? null : new Uri(baseAddress ?? new Uri("http://localhost/"), $"/api/photos/{Uri.EscapeDataString(photoId)}").ToString();
}
