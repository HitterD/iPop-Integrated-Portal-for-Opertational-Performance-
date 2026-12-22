namespace IPop.Web.Services;

/// Every member of a Directory scope (all pages) as person keys: the user id ("D"), else the NIK of a row without one.
/// A non-admin gets no NIK from the server (item 230 step C), so the id is what Chat, Mail and Calendar receive.
public static class DirectoryMemberFetch
{
    public static async Task<List<string>?> LoadAsync(Func<int, Task<DirectoryPageDto?>> fetchPage, Func<bool> isCurrent)
    {
        var members = new List<string>();
        var rows = 0;   // rows read, not keys kept: a row without any key must not make it fetch past the end
        for (var page = 1; ; page++)
        {
            if (!isCurrent()) return null;
            var result = await fetchPage(page);
            if (!isCurrent() || result is null) return null;
            rows += result.Items.Length;
            members.AddRange(result.Items.Select(Key).Where(k => k.Length > 0));
            if (rows >= result.Total || result.Items.Length == 0) break;
        }
        return isCurrent() ? members : null;
    }

    /// The phone's whole-company download, page by page. A failed page is asked again (<paramref name="attempts"/> in
    /// all); when it still fails, what already arrived is kept and marked incomplete. Null = no longer wanted.
    public static async Task<(List<DirectoryEmployeeDto> Items, bool Complete)?> LoadAllAsync(
        Func<int, Task<DirectoryPageDto?>> fetchPage, Func<bool> isCurrent, TimeSpan retryDelay, int attempts = 3)
    {
        var items = new List<DirectoryEmployeeDto>();
        for (var page = 1; ; page++)
        {
            DirectoryPageDto? result = null;
            for (var attempt = 1; result is null && attempt <= attempts; attempt++)
            {
                if (attempt > 1) await Task.Delay(retryDelay * (attempt - 1));
                if (!isCurrent()) return null;
                try { result = await fetchPage(page); }
                catch { /* a dropped or broken answer: try again */ }
                if (!isCurrent()) return null;
            }
            if (result is null) return (items, false);
            items.AddRange(result.Items);
            if (items.Count >= result.Total || result.Items.Length == 0) return (items, true);
        }
    }

    public static string Key(DirectoryEmployeeDto person) => person.UserId is { } id ? id.ToString("D") : person.Nik ?? "";
}
