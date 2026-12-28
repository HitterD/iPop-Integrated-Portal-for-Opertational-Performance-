using IPop.Application.Files;

namespace IPop.Web.Services;

/// <summary>
/// How the Files page shows one NAS site (BIGIS #55 approved mockup): a state key, a tone, an icon, a title, why
/// it happened, and the one action that fixes it. Pure, so the wording and the rules are tested without rendering.
/// Keys: ok, checking, wrong, blocked, held, expired, otp, timeout, none, error, ipop (iPop's own error while
/// asking; says nothing about the NAS). Text stays English.
/// </summary>
public sealed record NasSiteView(string Key, string Tone, string Icon, string Title, string Why, string Short, string Side,
    string? Action, string? ActionKind, string? Cause = null, DateTime? CheckedAtUtc = null)
{
    public bool IsOk => Key == "ok";
    public bool IsChecking => Key == "checking";
    /// <summary>Needs the user or ICT (counted on Manage sign-in).</summary>
    public bool IsProblem => Key is not ("ok" or "checking");
    /// <summary>Typing the password again can help here; Blocked / Not answering / code are skipped by "all sites".</summary>
    public bool CanSignIn => Key is "wrong" or "expired" or "none" or "error";
    /// <summary>Css for the existing dots: on | warn | err | wait | "".</summary>
    public string Css => Tone == "off" ? "" : Tone;

    /// <summary>The state key from the API's live status, the stored row, and whether a check is running.</summary>
    public static string KeyFor(SiteStatusDto? status, CredentialStatusDto? cred, bool checking)
    {
        if (checking) return "checking";
        if (status is null || status.State == SiteStates.Unchecked)
            return cred is not { HasCredential: true } ? "none" : cred.IsInvalid ? "wrong" : "checking";
        return status.State switch
        {
            SiteStates.Connected => "ok",
            SiteStates.NeedsLogin => "wrong",
            SiteStates.Blocked => "blocked",
            SiteStates.Held => "held",
            SiteStates.PasswordExpired => "expired",
            SiteStates.OtpRequired => "otp",
            SiteStates.Slow => "timeout",
            SiteStates.CheckFailed => "ipop",
            SiteStates.NotSignedIn => "none",
            _ => "error",
        };
    }

    /// <summary>
    /// The status to keep after a check: the API's answer; "check_failed" (Couldn't check, iPop error) when iPop
    /// itself failed to ask (<paramref name="ipopCause"/>, see <see cref="IpopCause"/>); or "slow" (Not answering)
    /// when the API still says unchecked, so the page never stays on "Checking…".
    /// </summary>
    public static SiteStatusDto AfterCheck(string server, SiteStatusDto? answer, string? ipopCause = null) =>
        answer is null
            ? new SiteStatusDto(server, SiteStates.CheckFailed, null, "iPop couldn't check this NAS.", DateTime.UtcNow, ipopCause ?? "ipop_network")
            : answer.State == SiteStates.Unchecked
                ? new SiteStatusDto(server, SiteStates.Slow, answer.Username, NasFailures.Message("unreachable"), DateTime.UtcNow)
                : answer;

    /// <summary>Cause code for a check that failed inside iPop: its HTTP status, or what went wrong in the browser.</summary>
    public static string IpopCause(int? httpStatus, Exception? ex = null) => httpStatus is { } s ? $"ipop_http_{s}" : ex switch
    {
        TaskCanceledException or TimeoutException => "ipop_timeout",
        System.Text.Json.JsonException => "ipop_json",
        _ => "ipop_network",
    };

    /// <summary>Short English text for a cause code (NAS causes and iPop's own); null when unknown.</summary>
    public static string? CauseText(string? cause) => cause switch
    {
        "ipop_timeout" => "iPop's server didn't answer in time",
        "ipop_json" => "iPop's server sent an unreadable answer",
        "ipop_network" => "iPop's server couldn't be reached",
        _ when cause is not null && cause.StartsWith("ipop_http_", StringComparison.Ordinal) => "iPop error, HTTP " + cause["ipop_http_".Length..],
        _ => NasCause.Describe(cause),
    };

    /// <summary>The shown wording of a state with the cause and the check time the API (or the check) reported.</summary>
    private NasSiteView WithStatus(SiteStatusDto s)
    {
        var v = this with { Cause = s.Cause, CheckedAtUtc = s.CheckedAtUtc };
        var what = CauseText(s.Cause);
        return Key switch
        {
            "timeout" => v with
            {
                Why = what is null ? Why : $"No reply ({what}). It may be restarting, or the link is down.",
                Side = s.CheckedAtUtc is { } t ? $"No reply from this NAS (checked {t.ToLocalTime():HH:mm} by iPop)." : Side,
            },
            "error" when what is not null => v with
            {
                Why = $"The NAS answered with an error ({what}). Try again, or sign in again.",
                Side = $"The NAS answered with an error ({what}).",
            },
            "ipop" => v with
            {
                Why = what is null ? Why : $"iPop couldn't ask this NAS ({what}). That is iPop's own error, not proof the NAS is down.",
                Side = what is null ? Side : $"iPop error: {what}.",
            },
            _ => v,
        };
    }

    /// <summary>The view key for a connect-all result code (the dialog's own attempt, not the stored status).</summary>
    public static string KeyForCode(string? code) => code switch
    {
        "ok" => "ok",
        "bad_credentials" or "account_disabled" => "wrong",
        "otp_required" => "otp",
        "ip_blocked" => "blocked",
        "held" => "held",
        "password_expired" => "expired",
        "unreachable" => "timeout",
        "missing_fields" or "no_credential" => "none",
        _ => "error",
    };

    /// <summary>The view for a state; pass the live <paramref name="status"/> to show its cause and check time.</summary>
    public static NasSiteView For(string key, string site, string? username, SiteStatusDto? status = null) =>
        status is null ? Plain(key, site, username) : Plain(key, site, username).WithStatus(status);

    private static NasSiteView Plain(string key, string site, string? username) => key switch
    {
        "ok" => new(key, "on", "circle-check", "Signed in", username is { Length: > 0 } u ? "as " + u : "", "", "", null, null),
        "wrong" => new(key, "warn", "key-round", "Wrong password", "The saved password was turned down. Sign in again.",
            "wrong password", "Saved password was turned down.", "Sign in", "signin"),
        "blocked" => new(key, "err", "shield-x", "Blocked by this NAS", "Too many failed sign-ins. ICT must unblock iPop; retyping won't help.",
            "blocked", "This NAS blocked iPop's address.", "Contact ICT", "ict"),
        "held" => new(key, "err", "circle-pause", "Paused for a few minutes", "Several sign-ins failed, so iPop stopped trying before this NAS blocks it.",
            "paused", "iPop paused sign-ins here.", "Try again", "retry"),
        "expired" => new(key, "warn", "calendar-clock", "Password expired", $"Change it in DSM on {site} first, then sign in here.",
            "password expired", "Change it in DSM, then sign in.", "Sign in", "signin"),
        "otp" => new(key, "warn", "smartphone", "NAS needs a verification code", "iPop can't enter codes. Contact ICT.",
            "needs a code", "iPop can't enter codes.", "Contact ICT", "ict"),
        "timeout" => new(key, "err", "wifi-off", "Not answering", "No reply. It may be restarting, or the link is down.",
            "not answering", "No reply from this NAS.", "Try again", "retry"),
        "checking" => new(key, "wait", "loader-circle", "Checking…", "Asking the NAS", "checking", "Asking the NAS…", null, null),
        "ipop" => new(key, "warn", "circle-alert", "Couldn't check (iPop error)", "iPop couldn't ask this NAS. That is iPop's own error, not proof the NAS is down. Try again.",
            "couldn't check", "iPop couldn't check this NAS.", "Try again", "retry"),
        "error" => new(key, "warn", "circle-alert", "NAS error", "The NAS answered with an error. Try again, or sign in again.",
            "NAS error", "The NAS answered with an error.", "Try again", "retry"),
        _ => new("none", "off", "plug", "Not signed in", "Sign in to see your folders.", "not signed in", "Not signed in yet.", "Sign in", "signin"),
    };

    /// <summary>Centre of the page for a site that can't show folders: heading, explanation, optional steps.</summary>
    public (string Heading, string Body, string[] Steps) Empty(string site) => Key switch
    {
        "timeout" => ($"{site} isn't answering", $"iPop asked the {site} NAS for your folders and got no reply. It may be restarting, or the network link to {site} is down. Your other sites still work.", []),
        "blocked" => ($"{site} has blocked iPop", $"After too many failed sign-ins, the {site} NAS now refuses iPop's address. Typing your password again won't help: ICT has to unblock iPop on this NAS.", []),
        "held" => ($"iPop paused sign-ins to {site}", $"Several sign-ins to {site} failed in a short time, so iPop stopped for a few minutes to keep the NAS from blocking it. Try again shortly.", []),
        "wrong" => ($"{site} didn't accept your password", $"The password saved for {site} was turned down. If you changed your DSM password recently, sign in again with the new one.", []),
        "expired" => ($"Your {site} password has expired", "", [$"Open DSM on {site} and change your password there.", "Come back and sign in with the new password."]),
        "otp" => ($"{site} asks for a verification code", $"This account has 2-step sign-in turned on at the {site} NAS. iPop can't enter verification codes, so ICT needs to look at this account.", []),
        "ipop" => ($"Couldn't check {site}", "iPop had a problem asking the NAS, so it doesn't know whether the NAS is up. This is iPop's own error. Try again; if it keeps happening, contact ICT.", []),
        "error" => ($"{site} returned an error", "The NAS answered, but with an error. Try again; if it keeps happening, sign in again.", []),
        _ => ($"Sign in to {site}", "Use your Synology (DSM) account. Your folders and permissions are the same as in File Explorer.", []),
    };

    /// <summary>Pre-filled ICT ticket. Never contains a password or the account name.</summary>
    public (string Title, string Description) IctTicket(string site, string siteName, string host, DateTime? sinceUtc, DateTime nowUtc)
    {
        var when = (sinceUtc ?? nowUtc).ToLocalTime();
        var description = string.Join("\n", new string?[]{
            $"Site: {site} ({siteName})",
            $"NAS: {host}",
            $"Status: {Title} ({Key})",
            $"What iPop saw: {Why}",
            CauseText(Cause) is { } cause ? $"Cause: {cause}" + (Cause is { Length: > 0 } c ? $" ({c})" : "") : null,
            $"Since: {when:dd MMM yyyy HH:mm}",
            "Reported from iPop Files." }.Where(l => l is not null));
        return ($"Files: {site} NAS - {Title}", description);
    }

    /// <summary>Summary over all sites for the sign-in dialog: tone + text (null when nothing to say).</summary>
    public static (string Tone, string Text) Summary(IReadOnlyList<(string Site, NasSiteView View)> sites, string? username)
    {
        var checking = sites.Where(s => s.View.IsChecking).Select(s => s.Site).ToList();
        if (checking.Count > 0) return ("wait", $"Checking {string.Join(", ", checking)}…");
        var problems = sites.Where(s => s.View.IsProblem).ToList();
        if (problems.Count == 0)
            return ("on", $"Signed in on all {sites.Count} sites" + (username is { Length: > 0 } ? $" as {username}." : "."));
        return ("err", $"{problems.Count} of {sites.Count} sites need you: " + string.Join(" · ", problems.Select(p => $"{p.Site} {p.View.Short}")) + ".");
    }

    /// <summary>What the dialog says after "Sign in": which sites now work and which still don't (and why).</summary>
    public static NasSignInResult Result(IReadOnlyList<string> signedIn, IReadOnlyList<(string Site, NasSiteView View)> stillBroken, int total, string? username)
    {
        if (stillBroken.Count == 0)
            return new("on", signedIn.Count == total
                ? $"Signed in on all {total} sites" + (username is { Length: > 0 } ? $" as {username}." : ".")
                : $"Signed in on {string.Join(", ", signedIn)}.", []);
        var lead = (signedIn.Count > 0 ? $"Signed in on {string.Join(", ", signedIn)}. " : "") + "Still not working:";
        return new("warn", lead, stillBroken.Select(b => $"{b.Site}: {b.View.Short}" + (b.View.Action is { } a ? $" ({char.ToLowerInvariant(a[0])}{a[1..]})" : "")).ToList());
    }
}

/// <summary>Outcome shown in the sign-in dialog after a submit.</summary>
public sealed record NasSignInResult(string Tone, string Lead, IReadOnlyList<string> Items);
