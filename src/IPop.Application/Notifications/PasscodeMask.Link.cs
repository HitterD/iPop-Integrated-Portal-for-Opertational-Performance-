using System.Text;
using System.Text.RegularExpressions;

namespace IPop.Application.Notifications;

/// The join link of a meeting. People paste more than an address there ("https://zoom.us/j/1 Passcode: 123456").
public static partial class PasscodeMask
{
    /// The link field as the Notifier may show it. An address stays whole, its passcode too, so "Join now" is one click (owner,
    /// 2026-12-23; hiding it where the link is printed needs a Notifier release). The text rules cover everything around it.
    public static string? JoinLink(string? link)
    {
        if (string.IsNullOrEmpty(link)) return link;
        var result = new StringBuilder(link.Length);
        var at = 0;
        foreach (var address in LinkAddress().EnumerateMatches(link))
        {
            if (address.Index > at) result.Append(Body(link[at..address.Index]));
            at = address.Index + address.Length;
            result.Append(link, address.Index, address.Length);
        }
        return (at < link.Length ? result.Append(Body(link[at..])) : result).ToString();
    }

    // Up to a blank, or to a passcode stuck to it ("…/j/1,Passcode:123456"). Without "https://" only at the start of the field:
    // further on "aB3.x/9" may be the passcode.
    private static Regex? linkAddress;
    private static Regex LinkAddress() => linkAddress ??= new(@"(?:https?://|^\s*(?:[a-z][a-z0-9+.-]*://|/|[a-z0-9-]+\.[a-z0-9.-]+[/?#]))(?:(?![,|(\[](?:" + Clear + "|" + Short + @")(?![\p{L}\p{N}]))[^\s<>])*", Opt | Built);
}
