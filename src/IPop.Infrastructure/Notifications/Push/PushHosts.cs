namespace IPop.Infrastructure.Notifications.Push;

/// The push services browsers use. A subscription endpoint comes from the client and the server posts to it, so any other
/// host would let a user aim the server at internal addresses.
public static class PushHosts
{
    // Exact hosts, or ".suffix" for services with a host per region.
    private static readonly string[] Allowed =
    [
        "fcm.googleapis.com", "android.googleapis.com", "jmt17.google.com",   // Chrome, Edge on Android, Opera, Samsung, Brave
        ".push.services.mozilla.com",                                          // Firefox
        ".notify.windows.com",                                                 // Edge
        ".push.apple.com",                                                     // Safari
    ];

    public static bool IsAllowed(string? endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort && u.UserInfo.Length == 0
        && Allowed.Any(a => a[0] == '.' ? u.IdnHost.EndsWith(a, StringComparison.OrdinalIgnoreCase) : u.IdnHost.Equals(a, StringComparison.OrdinalIgnoreCase));
}
