using IPop.Application.Hub;

namespace IPop.Web.Components.HubUi;

/// Words and small formats the Hub shows (times, sizes, file kinds, list status), kept in one place.
public static class HubText
{
    public static string Rel(DateTime utc) => Relative(utc, DateTime.UtcNow);

    /// Short time like X/Threads: "now", "5m", "3h", "2d", then "15 Dec".
    public static string Relative(DateTime utc, DateTime nowUtc)
    {
        var ago = nowUtc - utc;
        if (ago < TimeSpan.FromMinutes(1)) return "now";
        if (ago < TimeSpan.FromHours(1)) return $"{(int)ago.TotalMinutes}m";
        if (ago < TimeSpan.FromDays(1)) return $"{(int)ago.TotalHours}h";
        if (ago < TimeSpan.FromDays(7)) return $"{(int)ago.TotalDays}d";
        var l = utc.ToLocalTime();
        return l.Year == nowUtc.ToLocalTime().Year ? $"{l:d MMM}" : $"{l:d MMM yyyy}";
    }

    /// "just now", "12 min ago", "3h ago", "yesterday", "15 Dec" — for edit footers and history.
    public static string Ago(DateTime utc)
    {
        var ago = DateTime.UtcNow - utc;
        if (ago < TimeSpan.FromMinutes(1)) return "just now";
        if (ago < TimeSpan.FromHours(1)) return $"{(int)ago.TotalMinutes} min ago";
        if (ago < TimeSpan.FromDays(1)) return $"{(int)ago.TotalHours}h ago";
        if (ago < TimeSpan.FromDays(2)) return "yesterday";
        return $"{utc.ToLocalTime():d MMM}";
    }

    public static string Full(DateTime utc) => utc.ToLocalTime().ToString("dddd d MMMM yyyy, HH:mm");

    public static string Size(long b) => b >= 1024 * 1024 ? $"{b / 1024d / 1024:0.#} MB" : $"{Math.Max(1, b / 1024)} KB";

    public static string Day(DateTime d) => d.ToString("ddd d MMM");

    public static string StatusLabel(string s) => s switch { HubStatus.Solved => "Solved", HubStatus.Ongoing => "Ongoing", _ => "New" };

    public static string KindIcon(string k) => k switch
    {
        HubKinds.Problem => "triangle-alert",
        HubKinds.Clarity => "circle-help",
        HubKinds.Idea => "lightbulb",
        HubKinds.Change => "wrench",
        HubKinds.Buy => "shopping-cart",
        _ => "shapes",
    };

    /// PDFs are framed only from a view ticket (/api/media/view/…): that endpoint serves nothing but PDF, raster
    /// pictures, plain text and media with nosniff. A sandbox attribute is not used because it blocks Chrome's PDF
    /// viewer entirely (checked: every sandbox value showed the "blocked" page).
    public static bool IsViewTicket(string? url) => url is not null && Uri.TryCreate(url, UriKind.Absolute, out var u)
        && u.AbsolutePath.StartsWith("/api/media/view/", StringComparison.Ordinal);

    public static readonly IReadOnlySet<string> SafeImages = new HashSet<string> { "image/png", "image/jpeg", "image/gif", "image/webp" };

    /// image | video | pdf | doc | sheet | slide | file
    public static string KindOf(HubFileDto f) => KindOf(f.FileName, f.ContentType);

    public static string KindOf(string name, string? type)
    {
        type = (type ?? "").Split(';')[0].Trim().ToLowerInvariant();
        var ext = Path.GetExtension(name).ToLowerInvariant();
        // Only raster pictures are shown inline; anything else that calls itself image/* (SVG can carry script) is a file.
        if (SafeImages.Contains(type)) return "image";
        if (type.StartsWith("video/") || ext is ".mp4" or ".webm" or ".mov" or ".m4v") return "video";
        if (type == "application/pdf" || ext == ".pdf") return "pdf";
        if (ext is ".doc" or ".docx" or ".rtf" or ".odt" or ".txt") return "doc";
        if (ext is ".xls" or ".xlsx" or ".csv" or ".ods") return "sheet";
        if (ext is ".ppt" or ".pptx" or ".odp") return "slide";
        return "file";
    }

    public static string Ext(string name)
    {
        var e = Path.GetExtension(name).TrimStart('.').ToUpperInvariant();
        return e.Length is > 0 and <= 4 ? e : "FILE";
    }

    /// Colour of the little extension tag on a file card (PDF red, Word blue, Excel green…).
    public static string ExtColor(string kind) => kind switch
    {
        "pdf" => "#dc2626",
        "doc" => "#2563eb",
        "sheet" => "#1d6f42",
        "slide" => "#c2410c",
        "video" => "#44403c",
        _ => "#57534e",
    };

    /// "Abdul", "Abdul and Dedi", "Abdul, Dedi and 2 others".
    public static string Names(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        2 => $"{names[0]} and {names[1]}",
        3 => $"{names[0]}, {names[1]} and {names[2]}",
        _ => $"{names[0]}, {names[1]} and {names.Count - 2} others",
    };

    public static string First(string? name) => IPop.Application.PersonName.Short(name).Split(' ')[0];

    public static string Short(string? name) => IPop.Application.PersonName.Short(name);

    public static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";

    public static string Plural(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";

    /// The due pill: "Due Fri 19 Dec", "Late since Fri 12 Dec", "Solved 15 Dec", "No date".
    public static (string Css, string Icon, string Text) Due(string status, DateTime? due, DateTime? solvedAt)
    {
        if (status == HubStatus.Solved && solvedAt is { } s) return ("kindp", "circle-check", $"Solved {s.ToLocalTime():d MMM}");
        if (due is not { } d) return ("kindp", "calendar-clock", "No date");
        return d.Date < DateTime.Today ? ("late", "clock", $"Late since {Day(d)}") : ("kindp", "calendar-clock", $"Due {Day(d)}");
    }
}
