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

    /// <summary>
    /// Signs a copy of <paramref name="payload"/> with iat/exp added when <paramref name="lifetime"/> is given
    /// (the docserver rejects an editor config whose token has expired).
    /// </summary>
    public static string Sign(JsonNode payload, string secret, DateTimeOffset? now = null, TimeSpan? lifetime = null)
    {
        var claims = payload.DeepClone();
        if (now is { } issued && lifetime is { } life && claims is JsonObject o)
        {
            o["iat"] = issued.ToUnixTimeSeconds();
            o["exp"] = issued.Add(life).ToUnixTimeSeconds();
        }
        var head = Base64Url(Header);
        var body = Base64Url(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        var sig = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes($"{head}.{body}"));
        return $"{head}.{body}.{Base64Url(sig)}";
    }

    /// <summary>
    /// The verified claims, or null when the token is missing, not HS256, wrongly signed, expired, has a
    /// non-numeric exp, or (with <paramref name="requireExp"/>) has no exp at all.
    /// </summary>
    public static JsonElement? Validate(string? token, string secret, DateTimeOffset now, bool requireExp = false)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrEmpty(secret)) return null;
        var parts = token.Trim().Split('.');
        if (parts.Length != 3) return null;
        try
        {
            using (var header = JsonDocument.Parse(FromBase64Url(parts[0])))
            {
                if (header.RootElement.ValueKind != JsonValueKind.Object
                    || !header.RootElement.TryGetProperty("alg", out var alg)
                    || alg.ValueKind != JsonValueKind.String || alg.GetString() != "HS256") return null;
            }
            var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"));
            if (!CryptographicOperations.FixedTimeEquals(expected, FromBase64Url(parts[2]))) return null;

            var claims = JsonDocument.Parse(FromBase64Url(parts[1])).RootElement.Clone();
            if (claims.ValueKind != JsonValueKind.Object) return null;
            if (claims.TryGetProperty("exp", out var exp))
            {
                if (exp.ValueKind != JsonValueKind.Number || !exp.TryGetInt64(out var expSeconds)) return null;
                if (DateTimeOffset.FromUnixTimeSeconds(expSeconds) + Leeway < now) return null;
            }
            else if (requireExp) return null;
            return claims;
        }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// A callback's signed body. The docserver sends the token in the Authorization header with the body
    /// under "payload", or (JWT_IN_BODY) as a "token" field holding the body itself. The docserver always
    /// sets exp (services.CoAuthoring.token.outbox.expires, 5 min by default), so a token without one is
    /// refused. Only a callback-shaped body (string key + numeric status) counts, so an editor config the
    /// API signed with the same secret cannot be replayed as a callback.
    /// </summary>
    public static JsonElement? VerifiedCallback(string? authorizationHeader, string? bodyToken, string secret, DateTimeOffset now)
    {
        var header = authorizationHeader?.Trim();
        if (header is not null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var claims = Validate(header[7..], secret, now, requireExp: true);
            if (claims is { } c)
                return CallbackShaped(c.TryGetProperty("payload", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : c);
        }
        return Validate(bodyToken, secret, now, requireExp: true) is { } b ? CallbackShaped(b) : null;
    }

    /// <summary>
    /// The signed copy of the same callback in the body, or null. When the header would become too long the docserver signs a
    /// shortened callback for it, with an empty change history; the complete one is then only in the body's "token".
    /// </summary>
    public static JsonElement? FullCallback(JsonElement verified, string? bodyToken, string secret, DateTimeOffset now)
        => Validate(bodyToken, secret, now, requireExp: true) is { } claims && CallbackShaped(claims) is { } full
           && full.GetProperty("key").GetString() == verified.GetProperty("key").GetString()
           && full.GetProperty("status").GetRawText() == verified.GetProperty("status").GetRawText() ? full : null;

    private static JsonElement? CallbackShaped(JsonElement e)
        => e.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String
           && e.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Number ? e : null;

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string s)
    {
        var b = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(b.PadRight(b.Length + (4 - b.Length % 4) % 4, '='));
    }
}
