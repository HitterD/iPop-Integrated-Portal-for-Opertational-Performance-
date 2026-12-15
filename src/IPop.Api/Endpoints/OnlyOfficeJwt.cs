using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IPop.Api.Endpoints;

/// <summary>
/// HS256 tokens shared with the ONLYOFFICE Document Server (JWT_ENABLED=true, JWT_SECRET from the
/// <c>onlyoffice-jwt</c> Secret). The API signs the editor config and checks the token the docserver puts
/// on every callback; without it anyone who reaches /onlyoffice could open or save documents (audit item 62, B-2).
/// </summary>
public static class OnlyOfficeJwt
{
    /// Clock skew allowed between the API pod and the docserver pod.
    private static readonly TimeSpan Leeway = TimeSpan.FromMinutes(1);
    private static readonly byte[] Header = Encoding.UTF8.GetBytes("""{"alg":"HS256","typ":"JWT"}""");

    public static string Sign(JsonNode payload, string secret)
    {
        var head = Base64Url(Header);
        var body = Base64Url(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        var sig = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes($"{head}.{body}"));
        return $"{head}.{body}.{Base64Url(sig)}";
    }

    /// <summary>
    /// The verified claims, or null when the token is missing, not HS256, wrongly signed or expired.
    /// </summary>
    public static JsonElement? Validate(string? token, string secret, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrEmpty(secret)) return null;
        var parts = token.Trim().Split('.');
        if (parts.Length != 3) return null;
        try
        {
            using (var header = JsonDocument.Parse(FromBase64Url(parts[0])))
            {
                if (!header.RootElement.TryGetProperty("alg", out var alg) || alg.GetString() != "HS256") return null;
            }
            var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"));
            if (!CryptographicOperations.FixedTimeEquals(expected, FromBase64Url(parts[2]))) return null;

            var claims = JsonDocument.Parse(FromBase64Url(parts[1])).RootElement.Clone();
            if (claims.ValueKind != JsonValueKind.Object) return null;
            if (claims.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var expSeconds)
                && DateTimeOffset.FromUnixTimeSeconds(expSeconds) + Leeway < now)
                return null;
            return claims;
        }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// A callback's signed body. The docserver sends the token in the Authorization header with the body
    /// under "payload", or (JWT_IN_BODY) as a "token" field holding the body itself.
    /// </summary>
    public static JsonElement? VerifiedCallback(string? authorizationHeader, string? bodyToken, string secret, DateTimeOffset now)
    {
        var header = authorizationHeader?.Trim();
        if (header is not null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var claims = Validate(header[7..], secret, now);
            if (claims is { } c)
                return c.TryGetProperty("payload", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : c;
        }
        return Validate(bodyToken, secret, now);
    }

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string s)
    {
        var b = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(b.PadRight(b.Length + (4 - b.Length % 4) % 4, '='));
    }
}
