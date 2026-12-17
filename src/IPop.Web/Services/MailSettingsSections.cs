namespace IPop.Web.Services;

/// One part of the Mail settings panel (route /mail/settings/{Key}). Blurb is the one-line hint in the section list;
/// Intro says what the part does at the top of its page.
public sealed record MailSettingsSection(string Key, string Title, string Blurb, string Intro, string Icon);

/// The six parts of Mail settings, in the order the list shows them. An unknown or empty key means Display.
public static class MailSettingsSections
{
    public const string Root = "/mail/settings";

    public static readonly IReadOnlyList<MailSettingsSection> All =
    [
        new("display", "Display", "List density and tag chips", "How the message list looks. Changes apply right away on this device.", "eye"),
        new("signature", "Signature", "Text added to new mail and replies", "Added when you press the Signature button while writing or replying.", "pen-line"),
        new("out-of-office", "Out of office", "Automatic reply while you are away", "Sends an automatic reply to people who write to you while you are away.", "plane"),
        new("rules", "Rules & filters", "Label incoming mail for you", "Rules look at who sent a message and apply a label for you, so the inbox sorts itself.", "list-filter"),
        new("labels-tags", "Labels & tags", "Your labels, official and personal tags", "Labels sort mail into groups you choose. Tags are the [KPI]-style words at the start of a subject.", "tag"),
        new("templates", "Templates", "Emails you send often", "Save emails you send often and reuse them in one click from the New Message window.", "layout-template"),
    ];

    /// Older links and the phone sheet used these keys.
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ooo"] = "out-of-office", ["autoreply"] = "out-of-office", ["labels"] = "labels-tags", ["tags"] = "labels-tags",
    };

    /// The canonical key for a route value, or null when it is not one of the six (the page then shows Display).
    public static string? Canonical(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var k = key.Trim().ToLowerInvariant();
        if (Aliases.TryGetValue(k, out var alias)) return alias;
        return All.Any(s => s.Key == k) ? k : null;
    }

    public static MailSettingsSection Resolve(string? key) => All.First(s => s.Key == (Canonical(key) ?? All[0].Key));

    public static string Href(string? key = null) => Canonical(key) is { } k ? $"{Root}/{k}" : Root;
}
