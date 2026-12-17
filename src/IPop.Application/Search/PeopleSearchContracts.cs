namespace IPop.Application.Search;

/// One person in a People search (chat sidebar, Ctrl+K and the phone search all share this shape).
/// Office rule: Nik is filled only for admins and is null for everyone else (the avatar comes from PhotoId and AvatarColor,
/// opening a DM or calendar uses Id), so a non-admin client never receives a NIK in a People payload.
/// Mark is set only when another active colleague has the same name in the same department and
/// division: a short text (see PeopleSearch.TwinLabel) that tells the two apart. Null otherwise.
/// Nik stays here for the avatar and for opening the DM; it is never printed in these lists.
public sealed record PeoplePersonDto(
    Guid Id,
    string? Nik,
    string Name,
    string? Email,
    string? Department,
    string? Division,
    string? Mark,
    string? PhotoId,
    string AvatarColor,
    string PresenceStatus,
    /// With PresenceStatus "leave": first working day back, "yyyy-MM-dd" (server-side privacy applied). Null otherwise.
    string? BackOn = null);

/// One page of People. Total counts every match, not just this page.
public sealed record PeoplePageDto(IReadOnlyList<PeoplePersonDto> Items, int Total, int Page, int PageSize, bool HasMore);

/// What tells two same-name colleagues in the same unit apart.
public enum TwinMark { None, Email, Nik }

public static class PeopleSearch
{
    /// The one switch for the twin tiebreaker. Email while the office rule (no NIK shown to ordinary users) stands;
    /// flip to Nik only if the owner allows it. Nothing else needs to change: the server fills Mark, every list prints it.
    public const TwinMark Twins = TwinMark.Email;

    public static string? TwinLabel(string? email, string nik) => Twins switch
    {
        TwinMark.Email => string.IsNullOrWhiteSpace(email) ? null : email.Trim(),
        TwinMark.Nik => string.IsNullOrWhiteSpace(nik) ? null : $"NIK {nik.Trim()}",
        _ => null,
    };

    /// Rows loaded per request; the client asks for the next page when the list is scrolled near its end.
    public const int PageSize = 20;
    public const int MaxPageSize = 50;
    /// A longer query cannot name anyone (names and emails are shorter); cutting it keeps the LIKE patterns small.
    public const int MaxQueryLength = 100;

    /// Trim, collapse runs of whitespace ("ratna   dewi" finds "Ratna Dewi") and cap the length.
    public static string NormalizeQuery(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var s = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (s.Length <= MaxQueryLength) return s;
        // Never cut between the two halves of a surrogate pair (an emoji at the cut): a lone high surrogate is invalid
        // UTF-16 and Npgsql refuses to encode it (500).
        var cut = char.IsHighSurrogate(s[MaxQueryLength - 1]) ? MaxQueryLength - 1 : MaxQueryLength;
        return s[..cut].TrimEnd();
    }
    public const string Separator = " · ";

    /// "Department · Division", leaving out whichever is empty ("" when both are).
    public static string Line(string? department, string? division)
    {
        var parts = new[] { department, division }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim());
        return string.Join(Separator, parts);
    }
}
