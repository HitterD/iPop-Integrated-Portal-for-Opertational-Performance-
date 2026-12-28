namespace IPop.Web.Services;

/// What an attachment is, for the chips, cards and the preview viewer: its kind, icon, colour and whether it previews.
public static class MailAttachmentKinds
{
    public static string KindOf(MailAttachment a)
    {
        var mime = ChatAttachments.Mime(a.MimeType, a.FileName ?? "");
        if (mime.StartsWith("image/") && mime is not "image/svg+xml" and not "image/tiff" and not "image/heic" and not "image/heif") return "image";
        if (mime == "application/pdf") return "pdf";
        if (mime.StartsWith("video/")) return "video";
        if (mime is "text/plain" or "text/csv") return "text";
        var ext = ChatAttachments.Ext(a.FileName ?? "");
        if (ext is ".xls" or ".xlsx" or ".csv" or ".ods") return "sheet";
        if (ext is ".doc" or ".docx" or ".rtf" or ".odt") return "doc";
        if (ext is ".ppt" or ".pptx" or ".odp") return "slides";
        if (ext is ".zip" or ".rar" or ".7z" or ".gz" or ".tar") return "archive";
        return "file";
    }

    public static bool CanPreview(string kind) => kind is "image" or "pdf" or "text" or "video";

    public static string Icon(string kind) => kind switch
    {
        "image" => "image",
        "pdf" => "file-text",
        "video" => "video",
        "text" => "file-code",
        "sheet" => "file-spreadsheet",
        "doc" => "file-text",
        "slides" => "presentation",
        "archive" => "file-archive",
        _ => "file"
    };

    // Same family colours as chat file cards.
    public static string Accent(string kind) => kind switch
    {
        "pdf" => "#c0392b",
        "sheet" => "#1b7a3d",
        "doc" => "#1a56c4",
        "slides" => "#d35400",
        "image" => "#7b3fa0",
        "video" => "#0e7490",
        _ => "#5b6770"
    };

    public static string Ext(string? name)
    {
        var e = ChatAttachments.Ext(name ?? "").TrimStart('.');
        return e.Length is > 0 and <= 4 ? e.ToUpperInvariant() : "FILE";
    }

    public static string HumanSize(long b) => ChatAttachments.FormatSize(b);
}
