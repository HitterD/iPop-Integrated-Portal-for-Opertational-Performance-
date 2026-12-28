namespace IPop.Application.Notifications;

/// Where a notification may lead: a path inside iPop, nothing else. The C# twin of ipopOpenTarget (wwwroot/js/open-target.js),
/// used by the server before a link is stored and by the web app before it navigates; both run the same cases
/// (tests/open-target-cases.json).
public static class OpenTarget
{
    public const string Fallback = "/dashboard";

    /// The link unchanged when it is a path inside iPop, else null. Browsers drop tabs and line breaks from a URL, read "\" as
    /// "/" and resolve "/..//host" to "//host", so none of these may appear in the path.
    public static string? PathOrNull(string? to)
    {
        if (string.IsNullOrEmpty(to) || to.Length > 2048 || to[0] != '/' || to.Any(char.IsControl)) return null;
        var path = to.Split('?', '#')[0];
        if (path.Contains("//") || path.Contains('\\')) return null;
        // /open.html only forwards to its own "to": a link to it would loop.
        if (path.Equals("/open", StringComparison.OrdinalIgnoreCase) || path.Equals("/open.html", StringComparison.OrdinalIgnoreCase)) return null;
        return to;
    }

    /// For a click: always somewhere inside iPop.
    public static string Safe(string? to) => PathOrNull(to) ?? Fallback;
}
