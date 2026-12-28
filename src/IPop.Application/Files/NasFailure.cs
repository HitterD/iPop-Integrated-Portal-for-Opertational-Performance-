namespace IPop.Application.Files;

/// <summary>
/// Why a NAS sign-in or call failed. Only <see cref="BadCredentials"/> and <see cref="AccountDisabled"/>
/// mean the stored password itself is unusable; the rest leave the stored credential alone
/// (BIGIS #55: an IP block on SPJ used to mark every user's valid password as rejected).
/// </summary>
public enum NasFailure
{
    None,
    /// DSM 400: wrong account or password.
    BadCredentials,
    /// DSM 401/402: account disabled or not allowed to sign in.
    AccountDisabled,
    /// DSM 403/404/406: the NAS asks for a 2-step verification code (office NAS do not use 2FA).
    OtpRequired,
    /// DSM 407: the NAS Auto Block list holds iPop's address.
    IpBlocked,
    /// DSM 408/409/410: the password expired or must be changed in DSM.
    PasswordExpired,
    /// No answer at all: connect timeout, refused, TLS or HTTP transport error.
    Unreachable,
    /// iPop's own brake: too many refused sign-ins to this NAS lately, so iPop pauses instead of
    /// feeding the NAS Auto Block counter.
    Held,
    /// Nothing stored (or it can no longer be decrypted): the user has to sign in.
    NoCredential,
    /// The user moved to another NAS account while an operation was running: iPop stops it, because "/home" is
    /// another folder for the new account.
    AccountChanged,
    /// Any other DSM error.
    Other,
}

public static class NasFailures
{
    /// <summary>
    /// Maps a SYNO.API.Auth login error code. A missing code (no error envelope) is <see cref="NasFailure.Other"/>:
    /// iPop can't tell it was the password, so it must not invalidate the stored credential.
    /// </summary>
    public static NasFailure FromAuthCode(int? code) => code switch
    {
        400 => NasFailure.BadCredentials,
        401 or 402 => NasFailure.AccountDisabled,
        403 or 404 or 406 => NasFailure.OtpRequired,
        407 => NasFailure.IpBlocked,
        408 or 409 or 410 => NasFailure.PasswordExpired,
        _ => NasFailure.Other,
    };

    /// <summary>True when the stored password should be marked invalid (the user must re-enter it).</summary>
    public static bool InvalidatesCredential(this NasFailure f) => f is NasFailure.BadCredentials or NasFailure.AccountDisabled;

    /// <summary>True when the caller should be asked to sign in again (HTTP 401 instead of 502).</summary>
    public static bool NeedsSignIn(this NasFailure f) => f is NasFailure.BadCredentials or NasFailure.AccountDisabled or NasFailure.NoCredential;

    /// <summary>Stable code sent to the Web client; never an exception name.</summary>
    public static string Code(this NasFailure f) => f switch
    {
        NasFailure.None => "ok",
        NasFailure.BadCredentials => "bad_credentials",
        NasFailure.AccountDisabled => "account_disabled",
        NasFailure.OtpRequired => "otp_required",
        NasFailure.IpBlocked => "ip_blocked",
        NasFailure.PasswordExpired => "password_expired",
        NasFailure.Unreachable => "unreachable",
        NasFailure.Held => "held",
        NasFailure.NoCredential => "no_credential",
        NasFailure.AccountChanged => "account_changed",
        _ => "nas_error",
    };

    /// <summary>User-facing English text for a failure code (shared by API and Web).</summary>
    public static string Message(string? code) => code switch
    {
        "bad_credentials" => "The NAS did not accept this username or password.",
        "account_disabled" => "This NAS account is disabled or not allowed to sign in. Contact ICT.",
        "otp_required" => "This NAS asks for a verification code, which iPop does not support. Contact ICT.",
        "ip_blocked" => "This NAS has blocked iPop's address. Contact ICT to unblock it.",
        "password_expired" => "Your NAS password has expired. Change it in DSM, then sign in again.",
        "unreachable" => "The NAS didn't answer. It may be busy, slow or offline.",
        "held" => "Too many failed sign-ins to this NAS. iPop paused sign-ins for a few minutes.",
        "no_credential" => "Sign in to this NAS first.",
        "account_changed" => "The NAS account was changed while this was running, so iPop stopped. Some items may already be done: check them, then start again.",
        "ok" => "",
        _ => "The NAS returned an error. Try again later.",
    };

    public static string Message(this NasFailure f) => Message(f.Code());
}

/// <summary>
/// Honest per-site NAS status (BIGIS #55 F). <c>State</c>: connected | unchecked | slow | needs_login |
/// blocked | held | password_expired | otp_required | not_signed_in | error | check_failed (client only).
/// <c>Cause</c> is the <see cref="NasCause"/> code when the NAS gave no usable answer. "connected" only after a
/// real sign-in or call succeeded in this API process, never from the stored row alone.
/// </summary>
public record SiteStatus(string Server, string State, string? Username, string? Message, DateTime? CheckedAtUtc, string? Cause = null);

public static class SiteStates
{
    public const string Connected = "connected";
    public const string Unchecked = "unchecked";
    public const string Slow = "slow";
    public const string NeedsLogin = "needs_login";
    public const string Blocked = "blocked";
    public const string Held = "held";
    public const string PasswordExpired = "password_expired";
    public const string OtpRequired = "otp_required";
    public const string NotSignedIn = "not_signed_in";
    public const string Error = "error";
    /// iPop itself failed to ask (a non-2xx from its own API, a network or JSON error in the browser). Set by the
    /// Web client only; says nothing about the NAS.
    public const string CheckFailed = "check_failed";

    public static string FromFailure(NasFailure f) => f switch
    {
        NasFailure.None => Connected,
        NasFailure.Unreachable => Slow,
        NasFailure.BadCredentials or NasFailure.AccountDisabled => NeedsLogin,
        NasFailure.NoCredential => NotSignedIn,
        NasFailure.IpBlocked => Blocked,
        NasFailure.Held => Held,
        NasFailure.PasswordExpired => PasswordExpired,
        NasFailure.OtpRequired => OtpRequired,
        _ => Error,
    };

    /// <summary>States that need the user or ICT to act (the dashboard shows them as a warning).</summary>
    public static bool NeedsAttention(string state) => state is not (Connected or Unchecked or NotSignedIn);
}
