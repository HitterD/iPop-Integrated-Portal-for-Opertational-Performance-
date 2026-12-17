namespace IPop.Application.Search;

/// One person in a People search (chat sidebar, Ctrl+K and the phone search all share this shape).
/// ShowNik is true when another active colleague has the same name in the same department and
/// division, so the row needs the NIK to tell them apart.
public sealed record PeoplePersonDto(
    Guid Id,
    string Nik,
    string Name,
    string? Email,
    string? Department,
    string? Division,
    bool ShowNik,
    string PresenceStatus);

/// One page of People. Total counts every match, not just this page.
public sealed record PeoplePageDto(IReadOnlyList<PeoplePersonDto> Items, int Total, int Page, int PageSize, bool HasMore);

public static class PeopleSearch
{
    /// Rows loaded per request; the client asks for the next page when the list is scrolled near its end.
    public const int PageSize = 20;
    public const int MaxPageSize = 50;
    public const string Separator = " · ";

    /// "Department · Division", leaving out whichever is empty ("" when both are).
    public static string Line(string? department, string? division)
    {
        var parts = new[] { department, division }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim());
        return string.Join(Separator, parts);
    }
}
