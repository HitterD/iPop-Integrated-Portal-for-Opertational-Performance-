using IPop.Application.Notifications;
using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// The 08:00 and 13:00 summary (hub "notificationDigest"): one banner that says how many and where, never what. No sound,
/// and it stays until closed. Left to the Notifier when the one on this PC shows it (NotifierPresence.ShowsDigestFrom).
public partial class NotificationState
{
    public static readonly Guid DigestBannerId = new("d16e5700-0000-4000-8000-000000000001");
    public const string DigestType = "digest";

    internal async Task OnDigestAsync(NotificationDigest digest)
    {
        if (PracticeHold is not null || digest.Total <= 0) return;
        var session = _chatSessionGen;
        if (await _notifier.ShowsSummaryAsync(TimeSpan.FromSeconds(3))) return;   // the Notifier on this PC shows it
        try
        {
            // This device's push already shows it, unless an iPop window is in front (push-lifecycle.js, as sw.js decides).
            if (_js is not null && !await _js.InvokeAsync<bool>("ipopPush.pageShowsSummary")) return;
        }
        catch { }
        if (session != _chatSessionGen) return;   // signed out meanwhile
        DismissBanner(DigestBannerId);
        AddBanner(new ShellNotificationItem(DigestBannerId, DigestType, digest.Title, digest.Body, null, digest.At.ToLocalTime(), false,
            "normal", "/notifications"), stays: true);
    }
}
