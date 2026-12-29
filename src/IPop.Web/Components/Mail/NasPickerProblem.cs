using System.Net;
using System.Net.Http.Json;
using IPop.Web.Services;

namespace IPop.Web.Components.Mail;

/// <summary>
/// Why the "attach from NAS" picker has no listing to show. Wording, icon and tone come from the Files page
/// (<see cref="NasSiteView"/>), so a NAS that is down reads the same in both places.
/// </summary>
public sealed record NasPickerProblem(string Icon, string Tone, string Heading, string Body, string[] Steps, bool CanRetry, string? Hint = null)
{
    /// <summary>A Files site state key (timeout, none, wrong, blocked, …) for the site label.</summary>
    public static NasPickerProblem ForSite(string key, string site)
    {
        var view = NasSiteView.For(key, site, null);
        var (heading, body, steps) = view.Empty(site);
        return new(view.Icon, view.Tone, heading, body, steps,
            CanRetry: key is not ("blocked" or "otp"),
            // The picker has no sign-in form of its own, and leaving Mail to open one would be a surprise.
            Hint: key is "none" or "wrong" or "expired" ? "Sign in on the Files page, then try again." : null);
    }

    /// <summary>The problem behind a listing request that did not succeed.</summary>
    public static async Task<NasPickerProblem> FromResponseAsync(HttpResponseMessage res, string site)
    {
        if (res.StatusCode == HttpStatusCode.Forbidden)
            return new("lock", "warn", "You don't have access to iPop Files", "Ask ICT if you need it.", [], CanRetry: false);

        Error? error = null;
        try { error = await res.Content.ReadFromJsonAsync<Error>(); }
        catch { /* a proxy page or an empty body: iPop's own error, below */ }

        // Anything that is not the API's NAS answer says nothing about the NAS.
        if (error?.Code is not ("synology_error" or "synology_credential_required")) return ForSite("ipop", site);

        // DSM 105 / 407: this account may not open the folder. The API sends them as a plain NAS error.
        if (error is { Reason: "nas_error", Message: "Synology error 105" or "Synology error 407" })
            return new("lock", "warn", "You don't have access to this folder",
                $"Your {site} account isn't allowed to open it. Ask ICT if you need access.", [], CanRetry: false);

        return ForSite(NasSiteView.KeyForCode(error.Reason), site);
    }

    private sealed record Error(string? Code, string? Reason, string? Message);
}
