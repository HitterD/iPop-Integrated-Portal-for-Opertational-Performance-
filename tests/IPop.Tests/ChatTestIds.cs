using System.Security.Cryptography;
using System.Text;

namespace IPop.Tests;

/// Fixtures name people by a short key ("U1", "A"); Chat now identifies people by user id, so each key maps to ONE stable Guid.
internal static class ChatTestIds
{
    public static Guid Of(string key) => new(MD5.HashData(Encoding.UTF8.GetBytes(key.ToUpperInvariant())));
}
