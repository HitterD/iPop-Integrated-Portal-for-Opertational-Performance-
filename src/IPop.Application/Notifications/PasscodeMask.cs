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

    [GeneratedRegex(@"\b(pass(?:code|word))\b\s*(?:is\b|[:=·–-])?\s*[0-9]{3}[\s-]?[0-9]{3}(?![0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Written();

    /// The same, cut short by whoever made the preview: some digits, then the end or an ellipsis.
    [GeneratedRegex(@"\b(pass(?:code|word))\b\s*(?:is\b|[:=·–-])?\s*[0-9]{1,3}(?:[\s-]?[0-9]{1,2})?(?=…|\.\.\.|\s*$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WrittenCut();

    public static string Title(string? text) => Written().Replace(MeetingLinkMask.Hide(text), "$1 hidden");

    public static string Body(string? text) =>
        WrittenCut().Replace(Written().Replace(NoticeLine().Replace(MeetingLinkMask.Hide(text), "Open iPop to see the passcode."), "$1 hidden"), "$1 hidden");

    /// A meeting link without its fragment, where the passcode is; any other address is unchanged.
    public static string? Url(string? url) =>
        url is not null && url.Contains("/calls/j/", StringComparison.OrdinalIgnoreCase) ? url.Split('#', 2)[0] : url;

    public static NotificationDeliveryState Hide(NotificationDeliveryState d) => d with
    {
        Title = d.Title is null ? null : Title(d.Title), Body = d.Body is null ? null : Body(d.Body), TargetUrl = Url(d.TargetUrl),
    };
}
