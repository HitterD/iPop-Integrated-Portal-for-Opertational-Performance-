using IPop.Application.Files;

namespace IPop.Web.Services;

/// <summary>
/// What the Files page says about each NAS site (BIGIS #55). Pure functions so the wording and the
/// "connected only when it really is" rule are testable without rendering the page. Texts stay English.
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

    /// <summary>
    /// Sidebar/list line for one site: Css "on" | "warn" | "err" | "" and a short text. Order: the result of a
    /// connect-all just now, then the API's live status, then the stored row (never shown as "Connected").
    /// </summary>
    public static (string Css, string Text) SiteLine(SiteConnectResultDto? last, CredentialStatusDto? cred, SiteStatusDto? status)
    {
        if (last is not null)
            return last.Status switch
            {
                "connected" => ("on", "Connected"),
                "rejected" when last.Code is null or "bad_credentials" => cred is { IsInvalid: false }
                    ? ("on", $"Kept existing sign-in ({cred.Username})")
                    : ("warn", "Rejected, sign in to this site separately"),
                "unreachable" => ("err", "Unreachable right now"),
                _ => ("warn", Short(last.Code)),
            };
        if (status is not null && status.State != SiteStates.Unchecked)
            return status.State switch
            {
                SiteStates.Connected => ("on", status.Username is { Length: > 0 } u ? $"Connected as {u}" : "Connected"),
                SiteStates.NotSignedIn => ("", "Not connected"),
                SiteStates.Slow => ("err", "Slow or not answering"),
                _ => ("warn", Short(StateCode(status.State))),
            };
        if (cred is { HasCredential: true })
            return cred.IsInvalid ? ("warn", "Password no longer accepted") : ("on", $"Signed in as {cred.Username}");
        return ("", "Not connected");
    }

    /// <summary>Short per-site label for a cause code.</summary>
    public static string Short(string? code) => code switch
    {
        "bad_credentials" => "Password no longer accepted",
        "account_disabled" => "Account disabled on this NAS",
        "otp_required" => "NAS asks for a verification code",
        "ip_blocked" => "Blocked by the NAS, contact ICT",
        "held" => "Paused after failed sign-ins",
        "password_expired" => "Password expired, change it in DSM",
        "unreachable" => "Slow or not answering",
        _ => "NAS error, try again later",
    };

    private static string StateCode(string state) => state switch
    {
        SiteStates.NeedsLogin => "bad_credentials",
        SiteStates.Blocked => "ip_blocked",
        SiteStates.Held => "held",
        SiteStates.PasswordExpired => "password_expired",
        SiteStates.OtpRequired => "otp_required",
        _ => "nas_error",
    };

    /// <summary>Hint under an expanded site with no share list yet (B3): never "Loading…" forever.</summary>
    public static string ShareHint(string css, string? failedCode) =>
        failedCode is not null ? Short(failedCode) + " · open the site to try again"
        : css == "on" ? "Loading…" : "Not connected";

    /// <summary>The explanation under a failed folder load (B4), from the site's live status.</summary>
    public static string LoadErrorDetail(SiteStatusDto? status) => status?.State switch
    {
        null or SiteStates.Unchecked or SiteStates.Connected or SiteStates.Slow => "The NAS didn't answer. It may be busy or offline.",
        SiteStates.NotSignedIn => NasFailures.Message("no_credential"),
        _ => status.Message ?? NasFailures.Message(StateCode(status.State)),
    };

    /// <summary>Cause code for a site whose live status says something is wrong, else null.</summary>
    public static string? FailureCode(SiteStatusDto? status) => status?.State switch
    {
        null or SiteStates.Connected or SiteStates.Unchecked or SiteStates.NotSignedIn => null,
        SiteStates.Slow => "unreachable",
        _ => StateCode(status.State),
    };
}
