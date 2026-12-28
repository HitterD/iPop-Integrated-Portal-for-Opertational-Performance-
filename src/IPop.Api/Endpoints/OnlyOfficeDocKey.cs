using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;

namespace IPop.Api.Endpoints;

/// <summary>
/// ONLYOFFICE document keys (audit item 62, B-2/B-7). The key is HMAC(server|path|mtime|size|mode) under a
/// server secret, so it cannot be guessed from a path, survives API restarts, and changes by itself when the
/// file changes on the NAS (a save through the editor, SMB or Files). Edit and view sessions get different
/// keys, so every member of an edit session has passed the write check.
/// </summary>
public static class OnlyOfficeDocKey
{
    /// A "Save" (forcesave) inside an open session changes the file's mtime while the docserver keeps the old key.
    /// The new state is mapped back to the running session so later openers still join it instead of starting a
    /// second session that would overwrite the first. Only a convenience: losing it on restart is harmless.
    private static readonly TimeSpan ForcesaveAliasLifetime = TimeSpan.FromDays(7);

    public static byte[] Secret(IConfiguration cfg) => HMACSHA256.HashData(
        Encoding.UTF8.GetBytes(cfg["Jwt:Key"] ?? throw new InvalidOperationException("Jwt:Key is required")),
        Encoding.UTF8.GetBytes("ipop-onlyoffice-doc-key-v1"));

    /// <param name="account">For a file in "/home": the NAS account, because the same path is another file for another account.</param>
    public static string Compute(byte[] secret, string server, string path, long mtime, long size, bool edit, string? account = null)
    {
        var raw = $"{server.Trim().ToLowerInvariant()}|{path.Trim()}|{mtime}|{size}|{(edit ? "edit" : "view")}"
            + (account is null ? "" : "|" + account.ToLowerInvariant());
        return Convert.ToHexString(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(raw)))[..32].ToLowerInvariant();
    }

    /// <summary>The key to open with: the running session's key after a forcesave, else the computed one.</summary>
    public static string Resolve(IMemoryCache cache, string computed)
        => cache.TryGetValue(AliasKey(computed), out string? session) && !string.IsNullOrEmpty(session) ? session : computed;

    public static void RememberForcesave(IMemoryCache cache, string computedAfterSave, string sessionKey)
    {
        if (string.IsNullOrWhiteSpace(sessionKey) || computedAfterSave == sessionKey) return;
        cache.Set(AliasKey(computedAfterSave), sessionKey, ForcesaveAliasLifetime);
    }

    private static string AliasKey(string computed) => "onlyoffice:forcesave:" + computed;
}
