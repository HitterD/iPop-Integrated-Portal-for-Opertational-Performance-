using System.Globalization;
using IPop.Application.Notifications;

namespace IPop.Notifier.Core;

/// Hub event "notificationDigest" (08:00 and 13:00): how many stayed quiet and where, never what they say.
public sealed record DigestEvent(DateTime At, int Total, Dictionary<string, int>? ByCategory);

/// The words of the summary pop-up (mockup ipop-notifications screen 5, "Toast rangkuman"). Pure, no Windows parts
/// (compiled into IPop.Tests).
public static class DigestText
{
    /// Why the server kept a notification quiet, for the ones the summary counts. <paramref name="pushHeld"/>: only the
    /// push was held back (quietReason is empty, so it may pop up), older servers never send it.
    public static bool Counted(string? quietReason, string? pushHeld = null) =>
        quietReason is "important_only" or "quiet_hours" or "busy" || pushHeld is "quiet_hours" or "busy";

    /// The same, and not of a kind muted since: the server leaves those out of the summary too. <paramref name="mutedTypes"/>
    /// = the preference's comma list; <paramref name="coarse"/> = the inbox row's "type".
    public static bool Counted(string? quietReason, string? mutedTypes, string? eventType, string? targetUrl, string coarse,
        string? pushHeld = null) =>
        Counted(quietReason, pushHeld) && !NotificationCategory.IsMuted(
            (mutedTypes ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), eventType ?? "", targetUrl, coarse);

    /// The summary reaches every PC in the same minute: each waits a few seconds of its own before it reads the inbox.
    public static int ReadDelayMs(Random random) => random.Next(1000, 8000);

    public static string Title(int total) => total == 1 ? "1 quiet update" : $"{total} quiet updates";

    /// "5 mail · 4 chat · 2 iDesk · 1 news", most first.
    public static string Categories(IReadOnlyDictionary<string, int>? byCategory) => string.Join(" · ",
        (byCategory ?? new Dictionary<string, int>()).Where(c => c.Value > 0)
            .OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Value} {Label(c.Key)}"));

    private static string Label(string category) => category switch
    {
        "mention" => "mention",
        "chat" => "chat",
        "mail" => "mail",
        "tickets" => "iDesk",
        "task" => "projects",
        "meeting" => "calendar",
        "news" => "news",
        _ => "iPop",
    };

    /// The second line. <paramref name="since"/>: the oldest one counted (local time), null when the rows could not be
    /// read; <paramref name="owed"/>: how many of them still wait for an action, null = not known.
    public static string Note(DateTime? since, int? owed, DateTime now)
    {
        var from = since is { } s
            ? "Since " + (s.Date == now.Date ? "" : s.ToString("ddd ", CultureInfo.InvariantCulture)) + s.ToString("HH:mm", CultureInfo.InvariantCulture) + "."
            : "";
        var need = owed switch { null => "", 0 => "Nothing in here needs you right now.", 1 => "1 of them needs action.", _ => $"{owed} of them need action." };
        return string.Join(' ', new[] { from, need }.Where(x => x.Length > 0));
    }
}
