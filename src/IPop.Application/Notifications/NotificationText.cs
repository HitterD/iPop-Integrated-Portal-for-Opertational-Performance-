using System.Globalization;

namespace IPop.Application.Notifications;

/// Fits a notification text into its room without splitting a character.
public static class NotificationText
{
    public const int MaxTitle = 200;   // NotificationRequest.Title; PostgreSQL refuses a longer one and the notice is lost

    /// At most <paramref name="max"/> UTF-16 units, the "…" of a cut text included. An emoji or an accented letter stays whole.
    public static string Cut(string text, int max)
    {
        if (text.Length <= max) return text;
        var end = 0;
        while (StringInfo.GetNextTextElementLength(text.AsSpan(end)) is var next && end + next < max) end += next;
        return string.Concat(text.AsSpan(0, end), "…");
    }

    /// A title as it is stored; call it after <see cref="MeetingLinkMask.Hide"/>. One that has to be cut loses its passcodes first:
    /// the mask that runs when the notice leaves iPop does not recognize half a passcode.
    public static string Title(string title) => title.Length <= MaxTitle ? title : Cut(PasscodeMask.Title(title), MaxTitle);
}
