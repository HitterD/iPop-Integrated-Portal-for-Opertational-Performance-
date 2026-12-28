namespace IPop.Api.Notifications;

/// The web app and the iPop Notifier read the same hub and inbox. Only iPop open in a browser (or the Android app's web view)
/// is "inside iPop" and may show a meeting passcode. Everything else gets the hidden text: the Notifier's API calls say
/// "iPopNotifier/x", its hub connection sends SignalR's own agent, and an unknown client is treated the same way.
public static class InAppClient
{
    public static bool Is(HttpContext? http) =>
        http?.Request.Headers.UserAgent.ToString().StartsWith("Mozilla/", StringComparison.Ordinal) == true;
}
