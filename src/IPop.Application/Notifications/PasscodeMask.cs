using System.Text.RegularExpressions;

namespace IPop.Application.Notifications;

/// What a notification may say outside iPop (Web Push, the Android app, the Notifier): never a meeting passcode, neither in a
/// link (<see cref="MeetingLinkMask"/>) nor written out ("Passcode: 123 456" in invites, reminders and "New passcode").
/// The stored notification keeps it for the invitee inside iPop. Opening the notice needs no passcode: an invitee is let in
/// by name (MeetingRoomService.AdmitAsync).
public static partial class PasscodeMask
{
    /// The line our own meeting notices end with (MeetingEndpoints.RoomPasswordLine).
    [GeneratedRegex(@"(?<=^|[.!?]\s)Passcode: [0-9]{3} [0-9]{3}\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex NoticeLine();

    // As people type it: "passcode 483920", "*Passcode:* 483 920", "passcode (483920)", "passcode nya 483  920". Between the word
    // and the digits only marks, blanks and one small word, so "passcode changed by 120 people" is left alone.
    private const string Word = @"(?<![a-z0-9])[*_~`]{0,3}(pass(?:code|word))(?:nya)?(?![a-z0-9])" + Gap + @"(?:(?:is|nya|adalah)(?![a-z0-9])" + Gap + ")?";
    private const string Gap = @"(?:[\s:=·–*_~`""'-]|(?<open>[(\[])){0,8}";
    private const string End = @"[*_~`]{0,3}(?(open)[)\]]?)";

    [GeneratedRegex(Word + @"[0-9]{3}[\s-]{0,3}[0-9]{3}(?![0-9])" + End, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Written();

    /// The same, cut short by whoever made the preview: some digits, then the end or an ellipsis.
    [GeneratedRegex(Word + @"[0-9]{1,3}(?:[\s-]{0,3}[0-9]{1,2})?(?=…|\.\.\.|\s*$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WrittenCut();

    // The fragment of a meeting link, also when the link is encoded inside another address (?returnUrl=%2Fcalls%2Fj%2F…%23p%3D…).
    [GeneratedRegex(@"(?<=(?:/|%(?:25)*2F)calls(?:/|%(?:25)*2F)j(?:/|%(?:25)*2F).*?)(?:#|%(?:25)*23).*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex LinkFragment();

    /// Our own title "New passcode: {meeting}" names the meeting, whatever it is called ("2026").
    private const string OwnTitle = "New passcode: ";

    /// Every pattern here needs one of these words. Text without any is returned as it is: the patterns are tried at each
    /// position, which in the browser costs tens of milliseconds for one notification (a list of 50 waited 2 seconds).
    /// A new word in a pattern belongs here too.
    [GeneratedRegex("pass|pwd|sandi|kode|code|otp|pin", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Trigger();

    public static string Title(string? text)
    {
        var shown = MeetingLinkMask.Hide(text);
        if (!Trigger().IsMatch(shown)) return shown;
        var t = Written().Replace(UrlValue().Replace(shown, "hidden"), "$1 hidden");
        return t.StartsWith(OwnTitle, StringComparison.Ordinal) ? OwnTitle + TypedValues(t[OwnTitle.Length..], wholeText: false, meetingName: true) : TypedValues(t, wholeText: false);
    }

    public static string Body(string? text)
    {
        var shown = MeetingLinkMask.Hide(text);
        if (!Trigger().IsMatch(shown)) return shown;
        var t = NoticeLine().Replace(UrlValue().Replace(shown, "hidden"), "Open iPop to see the passcode.");
        return TypedValues(WrittenCut().Replace(Written().Replace(t, "$1 hidden"), "$1 hidden"), wholeText: true);
    }

    /// A meeting link without its fragment, where the passcode is; any other address is unchanged.
    public static string? Url(string? url) =>
        url is not null && url.Contains("calls", StringComparison.OrdinalIgnoreCase) ? LinkFragment().Replace(url, "") : url;

    public static NotificationDeliveryState Hide(NotificationDeliveryState d) => d with
    {
        Title = d.Title is null ? null : Title(d.Title), Body = d.Body is null ? null : Body(d.Body), TargetUrl = Url(d.TargetUrl),
    };
}
