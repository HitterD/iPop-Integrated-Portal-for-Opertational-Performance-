using IPop.Application.Mail;

namespace IPop.Api.Endpoints;

/// What a normal user may see of a colleague's identity in Mail responses: the NIK only for themselves. The pure rules,
/// separate from the endpoint filter so tests can state them per DTO. Admins skip all of it (the filter never calls in).
internal static class MailNikRedaction
{
    /// The response with every foreign NIK blanked ("" keeps the field shape clients already parse), or the same
    /// object when it carries none. me = the caller's user id (null: nothing is theirs).
    public static object Apply(object value, Guid? me) => value switch
    {
        MailDetailDto d => Detail(d, me),
        PagedResult<MailSummaryDto> p => p with { Items = p.Items.Select(s => Summary(s, me)).ToList() },
        PagedResult<MailReaderDto> p => p with { Items = p.Items.Select(r => Reader(r, me)).ToList() },
        PagedResult<MailRecipientDto> p => p with { Items = p.Items.Select(r => Recipient(r, me)).ToList() },
        ReplyAllDto r => r with { People = r.People.Select(x => Recipient(x, me)).ToList() },
        RecipientPreviewDto p => p with { Skipped = p.Skipped.Select(s => Skipped(s, me)).ToList() },
        MailStatsDto s => s with { Skipped = s.Skipped.Select(x => Skipped(x, me)).ToList() },
        MailGroupEndpoints.MailGroupDetailDto g => g with { Members = g.Members.Select(m => Member(m, me)).ToList() },
        IReadOnlyList<DeliveryReadStateDto> l => l.Select(x => Delivery(x, me)).ToList(),
        _ => value,
    };

    private static string Own(string nik, Guid? owner, Guid? me) => owner is { } o && o == me ? nik : "";

    private static MailSummaryDto Summary(MailSummaryDto s, Guid? me) => s with { SenderNik = Own(s.SenderNik, s.SenderId, me) };

    private static MailDetailDto Detail(MailDetailDto d, Guid? me) => d with
    {
        SenderNik = Own(d.SenderNik, d.SenderId, me),
        Recipients = d.Recipients.Select(r => Recipient(r, me)).ToList(),
        DeliveryState = d.DeliveryState.Select(x => Delivery(x, me)).ToList(),
    };

    /// An address built from the NIK (1001@company) would give the NIK away just as well: it goes with it.
    private static MailRecipientDto Recipient(MailRecipientDto r, Guid? me)
        => r.UserId == me ? r : r with { Nik = "", Email = EmbedsNik(r.Email, r.Nik) ? "" : r.Email };

    private static bool EmbedsNik(string? email, string nik)
        => nik.Length > 0 && !string.IsNullOrEmpty(email) && email.Contains(nik, StringComparison.OrdinalIgnoreCase);

    private static DeliveryReadStateDto Delivery(DeliveryReadStateDto x, Guid? me) => x with { Nik = Own(x.Nik, x.UserId, me) };

    private static MailReaderDto Reader(MailReaderDto r, Guid? me) => r with { Nik = Own(r.Nik, r.UserId, me) };

    private static SkippedRecipientDto Skipped(SkippedRecipientDto s, Guid? me) => s with { Nik = Own(s.Nik, s.UserId, me) };

    private static MailGroupEndpoints.MailGroupMemberDto Member(MailGroupEndpoints.MailGroupMemberDto m, Guid? me)
        => m with { Nik = Own(m.Nik, m.UserId, me) };

    /// NIK-shaped keys a normal user may no longer send: anything that is not a user id.
    public static bool IsNikKey(string? key) => !string.IsNullOrWhiteSpace(key) && !Guid.TryParse(key.Trim(), out _);

    public static bool HasNikKeys(IEnumerable<string>? keys) => keys?.Any(IsNikKey) == true;
}
