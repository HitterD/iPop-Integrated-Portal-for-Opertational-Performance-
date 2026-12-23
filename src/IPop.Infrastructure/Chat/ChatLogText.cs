using IPop.Application.Files;

namespace IPop.Infrastructure.Chat;

/// What a chat log line may say about a stored file and a failure. A stored path ends in the sender's own file name and the text of an
/// I/O or NAS exception can quote that path, so neither is ever written: ids, the exception type and a stable cause only.
public static class ChatLogText
{
    /// The random id a stored name starts with ("{id}_{what the sender called it}"), enough to find the file; "-" when it has none.
    public static string FileId(string? path)
    {
        var name = path is null ? "" : path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
        return name.Length > 33 && name[32] == '_' && Guid.TryParseExact(name[..32], "N", out _) ? name[..32] : "-";
    }

    /// The extension of a name or path, only when it looks like one ("pdf"): the text after a dot in "Surat.Budi Hartono" is still the name. "-" otherwise.
    public static string Extension(string? name)
    {
        var last = name is null ? "" : name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
        var ext = last.LastIndexOf('.') is var dot and >= 0 ? last[(dot + 1)..] : "";
        return ext.Length is > 0 and <= 5 && ext.All(char.IsAsciiLetterOrDigit) ? ext.ToLowerInvariant() : "-";
    }

    public static string Failure(Exception ex) => ex switch
    {
        SynoException s => $"SynoException (code {s.Code?.ToString() ?? "-"}, {s.Cause ?? s.FailureCode})",
        // NasCause calls any other IOException "network"; an error of this server's own disk has no socket underneath.
        UnauthorizedAccessException or IOException { InnerException: null } and not HttpIOException => $"{ex.GetType().Name} (disk)",
        _ => $"{ex.GetType().Name} ({NasCause.From(ex)})",
    };
}
