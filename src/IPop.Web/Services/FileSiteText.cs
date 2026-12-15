using IPop.Application.Files;

namespace IPop.Web.Services;

/// <summary>
/// Files page text helpers (BIGIS #55). Per-site wording lives in <see cref="NasSiteView"/>. Texts stay English.
/// </summary>
public static class FileSiteText
{
    /// <summary>Message for a failed credential save, from the API's reason code (B5).</summary>
    public static string CredentialError(string? reason) => reason switch
    {
        null or "" or "nas_error" => "The NAS could not check these credentials. Try again later.",
        "missing_fields" => "Username and password are required.",
        _ => NasFailures.Message(reason),
    };

    /// <summary>A read from the NAS file browser (/api/files…): the Files page explains these failures itself.</summary>
    public static bool IsNasRequest(string url)
    {
        var path = Uri.TryCreate(url, UriKind.Absolute, out var abs) ? abs.AbsolutePath : url;
        return path.StartsWith("/api/files", StringComparison.OrdinalIgnoreCase);
    }
}
