using System.Text.RegularExpressions;

namespace IPop.Application.Notifications;

/// A meeting link carries its passcode in the fragment: /calls/j/{Meeting ID}#p={passcode} (MeetingCodes.LinkPath, meeting-link.js).
/// Notification text leaves iPop through outside push services, so the whole link reads "Meeting link" there. The chat message,
/// mail or comment itself is never changed.
public static partial class MeetingLinkMask
{
    public const string Label = "Meeting link";

    // Optional origin, the path, then everything up to the next blank or the end of its tag, so a fragment some caller already cut short is hidden too.
    // Punctuation that closes the sentence stays. Three characters at least after the path: the label never makes a text longer.
    // Bold and the like inside the address, one tag or several in a row: the address goes on after them.
    private const string InnerTag = @"(?>(?:</?(?:a|b|i|u|s|em|strong|span|font|code|small|sub|sup|mark|wbr|del|ins|strike|label|o:p)\b[^<>]*>)+)(?=[^\s""<>])";
    private static Regex? link;
    private static Regex Link() => link ??= new(@"(?:https?://[^\s/]+|(?<![\w.-])[\w-]+(?:\.[\w-]+)+(?::\d+)?)?/calls/j/(?:[^\s""<>]|" + InnerTag + @"){3,}?(?=[.,;:!?…)\]}'*_~]*(?:[\s"">]|$|(?!" + InnerTag + ")<))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // The same link encoded inside another address (/login?returnUrl=%2Fcalls%2Fj%2F…%23p%3D…, once or more): that whole address.
    private static Regex? encodedLink;
    private static Regex EncodedLink() => encodedLink ??= new(@"(?<![^\s(\[<""'])[^\s(\[<""']*?%(?:25)*2Fcalls%(?:25)*2Fj%(?:25)*2F(?:[^\s""<>]|" + InnerTag + @")+?(?=[.,;:!?…)\]}'*_~]*(?:[\s"">]|$|(?!" + InnerTag + ")<))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// Call it before cutting a text to length.
    public static string Hide(string? text) =>
        string.IsNullOrEmpty(text) ? ""
        : text.Contains("calls", StringComparison.OrdinalIgnoreCase) ? EncodedLink().Replace(Link().Replace(text, Label), Label) : text;
}
