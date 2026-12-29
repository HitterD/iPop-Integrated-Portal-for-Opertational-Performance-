using System.Text.RegularExpressions;

namespace IPop.Application.Notifications;

/// What a notification may say outside iPop (Web Push, the Android app, the Notifier): never a meeting passcode, neither in a
/// link (<see cref="MeetingLinkMask"/>) nor written out ("Passcode: 123 456" in invites, reminders and "New passcode").
/// The stored notification keeps it for the invitee inside iPop. Opening the notice needs no passcode: an invitee is let in
/// by name (MeetingRoomService.AdmitAsync).
public static partial class PasscodeMask
{
    // These are built when first used, not source-generated: Compiled gives the server the same IL-compiled speed, and the
    // browser, which cannot compile, interprets them. Generated, patterns this large stalled every page for seconds while the
    // WebAssembly runtime optimised them (a list of notifications took 12 s to appear). Keep new patterns this way.
    private const RegexOptions Built = RegexOptions.Compiled;

    /// Invites, reminders and "New passcode" go only to people iPop lets in by name, so their passcode line becomes
    /// "no passcode needed". The same words written by a person (a Zoom passcode in an agenda) are only hidden.
    private static bool IsOwnNotice(string text) => text.StartsWith("Meeting \"", StringComparison.Ordinal)
        || text.Contains(" invited you to \"", StringComparison.Ordinal) || text.Contains(" changed the passcode of \"", StringComparison.Ordinal);

    /// The line our own meeting notices end with (MeetingEndpoints.RoomPasswordLine).
    private static Regex? noticeLine;
    private static Regex NoticeLine() => noticeLine ??= new(@"(?<=^|[.!?]\s)Passcode: [0-9]{3} [0-9]{3}\s*$", RegexOptions.CultureInvariant | Built);

    // As people type it: "passcode 483920", "*Passcode:* 483 920", "passcode (483920)", "passcode nya 483  920". Between the word
    // and the digits only marks, blanks and one small word, so "passcode changed by 120 people" is left alone.
    private const string Word = @"(?<![a-z0-9])[*_~`]{0,3}(pass(?:code|word))(?:nya)?(?![a-z0-9])" + Gap + @"(?:(?:is|nya|adalah)(?![a-z0-9])" + Gap + ")?";
    private const string Gap = @"(?:[\s:=·–*_~`""'-]|(?<open>[(\[])){0,8}";
    private const string End = @"[*_~`]{0,3}(?(open)[)\]]?)";

    private static Regex? written;
    private static Regex Written() => written ??= new(Word + @"[0-9]{3}[\s-]{0,3}[0-9]{3}(?![0-9])" + End, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | Built);

    /// The same, cut short by whoever made the preview: some digits, then the end or an ellipsis.
    private static Regex? writtenCut;
    private static Regex WrittenCut() => writtenCut ??= new(Word + @"[0-9]{1,3}(?:[\s-]{0,3}[0-9]{1,2})?(?=…|\.\.\.|\s*$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | Built);

    // The fragment of a meeting link, also when the link is encoded inside another address (?returnUrl=%2Fcalls%2Fj%2F…%23p%3D…).
    private static Regex? linkFragment;
    private static Regex LinkFragment() => linkFragment ??= new(@"(?<=(?:/|%(?:25)*2F)calls(?:/|%(?:25)*2F)j(?:/|%(?:25)*2F).*?)(?:#|%(?:25)*23).*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | Built);

    /// Our own title "New passcode: {meeting}" names the meeting, whatever it is called ("2026").
    private const string OwnTitle = "New passcode: ";

    public static string Title(string? text)
    {
        var t = Written().Replace(UrlValue().Replace(MeetingLinkMask.Hide(text), "hidden"), "$1 hidden");
        return t.StartsWith(OwnTitle, StringComparison.Ordinal) ? OwnTitle + TypedValues(t[OwnTitle.Length..], wholeText: false, meetingName: true) : TypedValues(t, wholeText: false);
    }

    public static string Body(string? text)
    {
        var t = UrlValue().Replace(MeetingLinkMask.Hide(text), "hidden");
        if (IsOwnNotice(t)) t = NoticeLine().Replace(t, "No passcode needed to join.");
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
