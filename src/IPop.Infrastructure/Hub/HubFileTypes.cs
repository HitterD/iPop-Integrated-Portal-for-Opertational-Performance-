namespace IPop.Infrastructure.Hub;

/// What a Hub upload is really allowed to be (BIGIS 68 review). The type the browser sends is never trusted:
/// pictures must carry PNG/JPEG/GIF/WebP magic bytes, a PDF must start with %PDF, and anything that a browser
/// would run as a document (SVG, HTML, XHTML, XML) is refused outright. Everything else is stored as a known
/// safe type for its extension, or application/octet-stream.
public static class HubFileTypes
{
    private static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".svg", ".svgz", ".html", ".htm", ".xhtml", ".xht", ".shtml", ".mht", ".mhtml", ".xml", ".xsl", ".xslt", ".hta",
    };

    private static readonly Dictionary<string, string> ByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = "application/pdf",
        [".doc"] = "application/msword", [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xls"] = "application/vnd.ms-excel", [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".ppt"] = "application/vnd.ms-powerpoint", [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".csv"] = "text/csv", [".txt"] = "text/plain", [".rtf"] = "application/rtf",
        [".odt"] = "application/vnd.oasis.opendocument.text", [".ods"] = "application/vnd.oasis.opendocument.spreadsheet",
        [".odp"] = "application/vnd.oasis.opendocument.presentation",
        [".mp4"] = "video/mp4", [".m4v"] = "video/mp4", [".webm"] = "video/webm", [".mov"] = "video/quicktime",
        [".mp3"] = "audio/mpeg", [".m4a"] = "audio/mp4", [".wav"] = "audio/wav", [".ogg"] = "audio/ogg",
        [".zip"] = "application/zip", [".7z"] = "application/x-7z-compressed", [".rar"] = "application/vnd.rar",
    };

    public const string Fallback = "application/octet-stream";

    public static bool IsBlocked(string? fileName, string? clientType)
    {
        if (BlockedExtensions.Contains(Path.GetExtension(fileName ?? ""))) return true;
        var t = (clientType ?? "").Split(';')[0].Trim().ToLowerInvariant();
        // Office files are "…openxmlformats…": only the document-like XML types are refused, not every "xml".
        return t.Contains("svg") || t.Contains("html") || t.Contains("javascript") || t is "text/xml" or "application/xml" or "text/xsl" or "application/xslt+xml";
    }

    /// The type to store, from the file's first bytes and its extension (the client's type only breaks ties
    /// between video/audio formats we already list).
    public static string Resolve(string? fileName, ReadOnlySpan<byte> head)
    {
        if (StartsWith(head, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return "image/png";
        if (StartsWith(head, [0xFF, 0xD8, 0xFF])) return "image/jpeg";
        if (StartsWith(head, "GIF87a"u8) || StartsWith(head, "GIF89a"u8)) return "image/gif";
        if (head.Length >= 12 && StartsWith(head, "RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
        if (StartsWith(head, "%PDF"u8)) return "application/pdf";
        var ext = Path.GetExtension(fileName ?? "");
        if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return Fallback;   // calls itself a PDF but isn't one
        return ByExtension.TryGetValue(ext, out var t) ? t : Fallback;
    }

    private static bool StartsWith(ReadOnlySpan<byte> head, ReadOnlySpan<byte> magic) => head.Length >= magic.Length && head[..magic.Length].SequenceEqual(magic);
}
