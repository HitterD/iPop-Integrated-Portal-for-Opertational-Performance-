using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace IPop.Infrastructure.Calendar.External;

/// Color: Google's calendar background colour ("#039be5"), null when Google sent none.
public sealed record GoogleCalendarInfo(string Id, string Name, bool Primary, string? Color = null);

public interface IGoogleCalendarClient
{
    bool IsConfigured { get; }
    /// accounts.google.com consent URL: calendar.readonly, offline access, consent prompt, PKCE S256.
    string AuthorizeUrl(string state, string codeChallenge);
    /// Authorization code → refresh token (null when Google sent none) + access token.
    Task<(string? RefreshToken, string AccessToken)> ExchangeCodeAsync(string code, string codeVerifier, CancellationToken ct);
    /// A fresh access token; throws <see cref="ExternalAuthException"/> on invalid_grant (revoked / expired).
    Task<string> RefreshAsync(string refreshToken, CancellationToken ct);
    Task<IReadOnlyList<GoogleCalendarInfo>> ListCalendarsAsync(string accessToken, CancellationToken ct);
    /// events.list with singleEvents=true over the window (every page). Cancelled/free/declined are flagged, not dropped.
    Task<IReadOnlyList<ICalEvent>> ListEventsAsync(string accessToken, string calendarId, DateTime fromUtc, DateTime toUtc, CancellationToken ct);
    /// Best effort: revoke the refresh token at Google.
    Task RevokeAsync(string token, CancellationToken ct);
}

/// Google Calendar API v3 + OAuth 2.0 over plain HttpClient (no Google SDK), like FcmTransport.
public sealed class HttpGoogleCalendarClient(HttpClient http, ExternalCalendarOptions options) : IGoogleCalendarClient
{
    public const string Scope = "https://www.googleapis.com/auth/calendar.readonly";
    private const string AuthEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    private const string RevokeEndpoint = "https://oauth2.googleapis.com/revoke";
    private const string Api = "https://www.googleapis.com/calendar/v3";
    private const int MaxPages = 20;

    public bool IsConfigured => options.GoogleConfigured;

    public string AuthorizeUrl(string state, string codeChallenge) => AuthEndpoint + "?" + Query(new()
    {
        ["client_id"] = options.GoogleClientId!, ["redirect_uri"] = options.GoogleRedirectUri!, ["response_type"] = "code",
        ["scope"] = Scope, ["access_type"] = "offline", ["prompt"] = "consent", ["include_granted_scopes"] = "false",
        ["state"] = state, ["code_challenge"] = codeChallenge, ["code_challenge_method"] = "S256",
    });

    public async Task<(string? RefreshToken, string AccessToken)> ExchangeCodeAsync(string code, string codeVerifier, CancellationToken ct)
    {
        using var doc = await TokenAsync(new()
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = codeVerifier,
            ["redirect_uri"] = options.GoogleRedirectUri!, ["client_id"] = options.GoogleClientId!, ["client_secret"] = options.GoogleClientSecret!,
        }, ct);
        var root = doc.RootElement;
        return (root.TryGetProperty("refresh_token", out var r) ? r.GetString() : null, root.GetProperty("access_token").GetString()!);
    }

    public async Task<string> RefreshAsync(string refreshToken, CancellationToken ct)
    {
        using var doc = await TokenAsync(new()
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken,
            ["client_id"] = options.GoogleClientId!, ["client_secret"] = options.GoogleClientSecret!,
        }, ct);
        return doc.RootElement.GetProperty("access_token").GetString()!;
    }

    private async Task<JsonDocument> TokenAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var res = await http.PostAsync(TokenEndpoint, new FormUrlEncodedContent(form), ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            var error = TryError(body);
            if (error is "invalid_grant" or "unauthorized_client") throw new ExternalAuthException("Google access was revoked or expired (invalid_grant)");
            throw new HttpRequestException($"Google token endpoint answered {(int)res.StatusCode} {error}", null, res.StatusCode);
        }
        return JsonDocument.Parse(body);
    }

    private static string? TryError(string body)
    {
        try { using var d = JsonDocument.Parse(body); return d.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null; }
        catch (JsonException) { return null; }
    }

    public async Task<IReadOnlyList<GoogleCalendarInfo>> ListCalendarsAsync(string accessToken, CancellationToken ct)
    {
        var list = new List<GoogleCalendarInfo>();
        string? page = null;
        for (var i = 0; i < MaxPages; i++)
        {
            using var doc = await GetAsync($"{Api}/users/me/calendarList?minAccessRole=freeBusyReader&maxResults=250" + (page is null ? "" : "&pageToken=" + Uri.EscapeDataString(page)), accessToken, ct);
            foreach (var c in Items(doc.RootElement))
            {
                var id = Str(c, "id");
                if (id is null) continue;
                var name = Str(c, "summaryOverride") ?? Str(c, "summary") ?? id;
                list.Add(new GoogleCalendarInfo(id, name.Length > 200 ? name[..200] : name, c.TryGetProperty("primary", out var p) && p.ValueKind == JsonValueKind.True,
                    HexColor(Str(c, "backgroundColor"))));
            }
            page = Str(doc.RootElement, "nextPageToken");
            if (page is null) break;
        }
        return list;
    }

    public async Task<IReadOnlyList<ICalEvent>> ListEventsAsync(string accessToken, string calendarId, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var list = new List<ICalEvent>();
        string? page = null;
        for (var i = 0; i < MaxPages; i++)
        {
            var url = $"{Api}/calendars/{Uri.EscapeDataString(calendarId)}/events?singleEvents=true&showDeleted=false&maxResults=2500"
                + "&timeMin=" + Uri.EscapeDataString(fromUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))
                + "&timeMax=" + Uri.EscapeDataString(toUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))
                + (page is null ? "" : "&pageToken=" + Uri.EscapeDataString(page));
            using var doc = await GetAsync(url, accessToken, ct);
            list.AddRange(Items(doc.RootElement).Select(TryParseEvent).OfType<ICalEvent>());
            page = Str(doc.RootElement, "nextPageToken");
            if (page is null) break;
        }
        return list;
    }

    /// A malformed item is skipped instead of failing the whole calendar.
    private static ICalEvent? TryParseEvent(JsonElement e)
    {
        try { return ParseEvent(e); }
        catch (Exception ex) when (ex is ArgumentException or OverflowException or FormatException or InvalidOperationException) { return null; }
    }

    /// One events.list item → the shared event shape (Uid = the instance id, already unique per occurrence).
    public static ICalEvent? ParseEvent(JsonElement e)
    {
        var id = Str(e, "id");
        if (id is null || !e.TryGetProperty("start", out var s) || !e.TryGetProperty("end", out var en)) return null;
        var start = When(s);
        var end = When(en);
        if (start is null || end is null) return null;
        var declined = e.TryGetProperty("attendees", out var att) && att.ValueKind == JsonValueKind.Array
            && att.EnumerateArray().Any(a => a.TryGetProperty("self", out var self) && self.ValueKind == JsonValueKind.True
                && Str(a, "responseStatus") == "declined");
        var endUtc = end.Value.Utc < start.Value.Utc ? start.Value.Utc : end.Value.Utc;
        return new ICalEvent(id, null, Str(e, "summary") is { Length: > 0 } t ? t.Trim() : "(no title)",
            Str(e, "location") is { Length: > 0 } l ? l.Trim() : null, Str(e, "description") is { Length: > 0 } d ? d.Trim() : null,
            start.Value.Utc, endUtc, start.Value.AllDay, Str(e, "transparency") == "transparent", Str(e, "status") == "cancelled", declined, false);
    }

    private static (DateTime Utc, bool AllDay)? When(JsonElement w)
    {
        if (Str(w, "dateTime") is { } dt && DateTimeOffset.TryParse(dt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return (dto.UtcDateTime, false);
        if (Str(w, "date") is { } d && DateTime.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return (DateTime.SpecifyKind(day, DateTimeKind.Utc), true);
        return null;
    }

    public async Task RevokeAsync(string token, CancellationToken ct)
    {
        using var res = await http.PostAsync(RevokeEndpoint, new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = token }), ct);
    }

    private async Task<JsonDocument> GetAsync(string url, string accessToken, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var res = await http.SendAsync(req, ct);
        if (res.StatusCode == HttpStatusCode.Unauthorized) throw new ExternalAuthException("Google access was revoked or expired (401)");
        res.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await res.Content.ReadAsStreamAsync(ct));
    }

    private static IEnumerable<JsonElement> Items(JsonElement root) =>
        root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array ? items.EnumerateArray() : [];

    /// Only a plain "#rrggbb" is kept, so a colour from Google can never carry anything else into a style attribute.
    public static string? HexColor(string? value) =>
        value is { Length: 7 } v && v[0] == '#' && v.Skip(1).All(Uri.IsHexDigit) ? v.ToLowerInvariant() : null;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Query(Dictionary<string, string> q) =>
        string.Join("&", q.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
}
