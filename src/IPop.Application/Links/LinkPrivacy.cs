using System.Text.RegularExpressions;

namespace IPop.Application.Links;

/// Keeps a meeting passcode out of places a link's text travels to. iPop meeting links are /calls/j/{Meeting ID}#p={passcode}: the
/// fragment is safe in an address bar (browsers never send it) but not once the link is copied into a query string, a notification
/// or a search result. The message itself and its href are never changed. Shared by the server and the client; keep it dependency-free.
public static partial class LinkPrivacy
{
    /// The URL without its fragment: what may be sent to GET /api/link-preview (the fragment never changes the page's metadata).
    public static string WithoutFragment(string url)
    {
        var hash = url.IndexOf('#');
        return hash < 0 ? url : url[..hash];
    }

    /// True for an iPop meeting link on any host (iPop answers on several names and addresses), whatever the letter case or escaping,
    /// and for an address that carries one inside (/login?returnUrl=%2Fcalls%2Fj%2F…%23p%3D…, encoded once or more).
    /// Such a link gets no preview at all.
    public static bool IsMeetingLink(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && IsMeetingLink(uri);

    public static bool IsMeetingLink(Uri uri) =>
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && (MeetingPathRx().IsMatch(Uri.UnescapeDataString(uri.AbsolutePath)) || EmbeddedMeetingRx().IsMatch(uri.OriginalString));

    /// Plain text with the fragment removed from every meeting link in it; other links and the punctuation after a link stay.
    public static string WithoutMeetingPasscodes(string text) =>
        text.Contains("calls", StringComparison.OrdinalIgnoreCase) ? MeetingFragmentRx().Replace(text, "$1") : text;

    [GeneratedRegex(@"^/+calls/+j/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MeetingPathRx();

    // A slash is "/" or its escape, escaped any number of times (%2F, %252F, …); "#" likewise (%23, %2523, …).
    [GeneratedRegex(@"(?:/|%(?:25)*2F)calls(?:/|%(?:25)*2F)+j(?:/|%(?:25)*2F)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedMeetingRx();

    // The lookahead ends the fragment before sentence punctuation that closes the link ("…#p=483920, now").
    [GeneratedRegex(@"((?:/|%(?:25)*2F)calls(?:/|%(?:25)*2F)j(?:/|%(?:25)*2F)[^\s#<>""']*?)(?:#|%(?:25)*23)[^\s<>""']*?(?=[.,;:!?)\]}]*(?:[\s<>""']|$))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MeetingFragmentRx();
}
