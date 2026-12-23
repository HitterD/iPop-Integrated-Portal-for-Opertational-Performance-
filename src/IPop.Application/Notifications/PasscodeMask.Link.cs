using System.Text;
using System.Text.RegularExpressions;

namespace IPop.Application.Notifications;

/// The join link of a meeting. People paste more than an address there ("https://zoom.us/j/1 Passcode: 123456").
public static partial class PasscodeMask
{
    /// The link field as the Notifier may show it: addresses by <see cref="Address"/>, everything around them by the text rules.
    public static string? JoinLink(string? link)
    {
        if (string.IsNullOrEmpty(link)) return link;
        var result = new StringBuilder(link.Length);
        var at = 0;
        foreach (var address in LinkAddress().EnumerateMatches(link))
        {
            if (address.Index > at) result.Append(Body(link[at..address.Index]));
            at = address.Index + address.Length;
            result.Append(Address(link[address.Index..at]));
        }
        return (at < link.Length ? result.Append(Body(link[at..])) : result).ToString();
    }

    /// The one place that decides about a passcode inside the address itself. It is taken out, so the address still works and the
    /// meeting asks for it. To keep it ("Join now" without typing), return the address as it is.
    private static string Address(string address)
    {
        var clean = EncodedParameter().Replace(UrlParameter().Replace(MeetingFragment().Replace(address, ""), ""), "");
        return clean == address ? address : clean.TrimEnd('?', '&');
    }

    // Up to a blank, or to a passcode stuck to it ("…/j/1,Passcode:123456"). Without "https://" only at the start of the field:
    // further on "aB3.x/9" may be the passcode.
    [GeneratedRegex(@"(?:https?://|^\s*(?:[a-z][a-z0-9+.-]*://|/|[a-z0-9-]+\.[a-z0-9.-]+[/?#]))(?:(?![,|(\[](?:" + Clear + "|" + Short + @")(?![\p{L}\p{N}]))[^\s<>])*", Opt)]
    private static partial Regex LinkAddress();

    private const string Parameter = "(?:pwd|passcode|password|passwd|pin)";

    [GeneratedRegex("(?<=[?&])" + Parameter + @"=[^&#\s]*(?:&|(?=#|\s|$))", Opt)]
    private static partial Regex UrlParameter();

    /// The same inside another address (Outlook safe link: ?url=https%3A%2F%2Fzoom.us%2Fj%2F1%3Fpwd%3DaB3), up to the next
    /// parameter that is encoded just as often.
    [GeneratedRegex("(?<=(?<e>%(?:25)*)(?:3F|26))" + Parameter + @"\k<e>3D(?:(?!\k<e>(?:26|23))[^&#\s])*(?:\k<e>26)?", Opt)]
    private static partial Regex EncodedParameter();
}
