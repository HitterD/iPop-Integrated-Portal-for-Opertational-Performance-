using System.Text;
using System.Text.Json;

namespace IPop.Notifier.Core;

/// The signed-in user's id, read from the access token the server issued ("sub", a Guid; the same claim the API trusts).
/// Nothing is verified here: the token comes from our own login/refresh call and the id is only used to tell my own
/// messages and rows apart in what the API returns (NIK is admin-only, so the server may stop sending it). No Windows
/// types, so the test project compiles this file directly.
public static class TokenUser
{
    public static Guid? IdOf(string? jwt)
    {
        var parts = (jwt ?? "").Split('.');
        if (parts.Length != 3 || parts[1].Length == 0) return null;
        try
        {
            var b64 = parts[1].Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(b64)));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var claim in new[] { "sub", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier" })
                if (doc.RootElement.TryGetProperty(claim, out var v) && v.ValueKind == JsonValueKind.String && Guid.TryParse(v.GetString(), out var id))
                    return id;
        }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException) { }
        return null;
    }
}
