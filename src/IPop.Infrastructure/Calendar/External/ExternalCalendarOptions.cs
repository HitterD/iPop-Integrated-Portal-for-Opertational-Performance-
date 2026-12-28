using Microsoft.Extensions.Configuration;

namespace IPop.Infrastructure.Calendar.External;

/// Connected calendars settings (#110), all from server configuration — users never type a host or URL.
/// CalDav:BaseUrl (https only, default https://mail.kapalapi.co.id); GoogleCalendar:ClientId / ClientSecret / RedirectUri
/// (RedirectUri defaults to {App:PublicWebUrl}/api/calendar/connect/google/callback); App:PublicWebUrl for links.
public sealed class ExternalCalendarOptions
{
    public const string DefaultCalDavBase = "https://mail.kapalapi.co.id";
    public const string CallbackPath = "/api/calendar/connect/google/callback";
    /// Google's public "Hari libur di Indonesia" calendar (no account, no OAuth): national holidays and cuti bersama, names in Indonesian.
    public const string DefaultHolidayIcsUrl = "https://calendar.google.com/calendar/ical/id.indonesian%23holiday%40group.v.calendar.google.com/public/basic.ics";

    public Uri? CalDavBase { get; init; }
    public string? GoogleClientId { get; init; }
    public string? GoogleClientSecret { get; init; }
    public string? GoogleRedirectUri { get; init; }
    public string PublicWebUrl { get; init; } = "";
    /// Calendar:HolidayIcsUrl (server config only). Must be an absolute https URL (checked by <see cref="IsHttpsUrl"/> before every sync,
    /// like CalDav:BaseUrl); tests swap the HttpMessageHandler, not the scheme.
    public string HolidayIcsUrl { get; init; } = DefaultHolidayIcsUrl;

    public bool GoogleConfigured => !string.IsNullOrWhiteSpace(GoogleClientId) && !string.IsNullOrWhiteSpace(GoogleClientSecret)
        && !string.IsNullOrWhiteSpace(GoogleRedirectUri);

    public static ExternalCalendarOptions From(IConfiguration config)
    {
        var publicWeb = (config["App:PublicWebUrl"] ?? "").Trim().TrimEnd('/');
        var redirect = config["GoogleCalendar:RedirectUri"];
        if (string.IsNullOrWhiteSpace(redirect) && publicWeb.Length > 0) redirect = publicWeb + CallbackPath;
        return new ExternalCalendarOptions
        {
            CalDavBase = HttpsBase(config["CalDav:BaseUrl"] is { Length: > 0 } b ? b : DefaultCalDavBase),
            GoogleClientId = config["GoogleCalendar:ClientId"]?.Trim(),
            GoogleClientSecret = config["GoogleCalendar:ClientSecret"]?.Trim(),
            GoogleRedirectUri = redirect?.Trim(),
            PublicWebUrl = publicWeb,
            HolidayIcsUrl = config["Calendar:HolidayIcsUrl"] is { Length: > 0 } h ? h.Trim() : DefaultHolidayIcsUrl,
        };
    }

    /// An absolute https URL without user info.
    public static bool IsHttpsUrl(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(u.UserInfo);

    /// Only an absolute https URL without user info, path reduced to its origin.
    public static Uri? HttpsBase(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(u.UserInfo)
            ? new Uri(u.GetLeftPart(UriPartial.Authority) + "/") : null;
}
