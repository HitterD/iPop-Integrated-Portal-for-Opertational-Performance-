namespace IPop.Application.Notifications;

/// "Edits not saved": the ONLYOFFICE edits the NAS refused are kept as a copy the person can download (module Files,
/// /api/onlyoffice/kept-edits). Its link opens the notification itself, "/notifications?open=kept-edit:{id}".
public static class KeptEditNotice
{
    public const string EventType = "files.edits_kept", KeyKind = "kept-edit";
    /// The page that opens one notification, by its target key.
    public const string OpenPath = "/notifications", OpenQuery = "open";

    public static bool Is(string? eventType) => string.Equals(eventType?.Trim(), EventType, StringComparison.OrdinalIgnoreCase);

    /// Which copy the link is about; null for every other link.
    public static Guid? IdOf(string? targetUrl)
    {
        const string prefix = OpenPath + "?" + OpenQuery + "=" + KeyKind + ":";
        return targetUrl is not null && targetUrl.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(targetUrl[prefix.Length..].Split('&', '#')[0], out var id) ? id : null;
    }
}
