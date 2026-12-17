using IPop.Application.Calls;

namespace IPop.Web.Pages;

/// Calls › Recents: how a call-history row reads (direction, result, icon, durations, date headings). Split out of
/// Calls.razor (calls clarity) so the page stays under the size limit.
public partial class Calls
{
    private static bool HistoryMatches(CallHistoryDto h, string filter) => filter switch
    {
        // Calls I did not pick up — the ones worth calling back.
        "missed" => h.Direction.Equals("incoming", StringComparison.OrdinalIgnoreCase)
                    && h.Result.Equals("missed", StringComparison.OrdinalIgnoreCase),
        "incoming" => h.Direction.Equals("incoming", StringComparison.OrdinalIgnoreCase),
        "outgoing" => h.Direction.Equals("outgoing", StringComparison.OrdinalIgnoreCase),
        _ => true,
    };

    private static string HistoryDirection(CallHistoryDto h) => h.Direction.Equals("outgoing", StringComparison.OrdinalIgnoreCase) ? "Outgoing" : "Incoming";
    private static string CallIcon(CallHistoryDto h) => h.Result switch
    {
        "missed" => "phone-missed",
        "declined" or "canceled" or "no-answer" or "busy" => "phone-off",
        _ => h.Direction.Equals("outgoing", StringComparison.OrdinalIgnoreCase) ? "phone-outgoing" : "phone-incoming",
    };

    /// History result as the user reads it; the raw values come from CallService.RecordHistory.
    private static string ResultLabel(CallHistoryDto h) => h.Result switch
    {
        "completed" => h.Quality == "poor" ? $"{DurationLabel(h)} · weak connection" : DurationLabel(h),
        "missed" => "Missed",
        "declined" => "Declined",
        "canceled" => "Canceled",
        "no-answer" => "No answer",
        "busy" => "On another call",
        _ => h.Result,
    };

    private static string ResultClass(CallHistoryDto h) => h.Result switch
    {
        "completed" => "ok",
        "missed" => "bad",
        "declined" => "bad",
        _ => "muted",
    };

    /// Who a 1:1 row is with, for Call / Chat / Profile: the user id (a NIK is admin-only, the server sends it to
    /// admins alone), the NIK only from an older server. Null for group and ad-hoc rows (no single person).
    internal static string? PeerKey(CallHistoryDto h) =>
        h.PeerUserId is { } id ? id.ToString() : string.IsNullOrWhiteSpace(h.PeerNik) ? null : h.PeerNik;

    private string? PeerPhoto(CallHistoryDto h) => CallSvc.PhotoUrl(h.PeerPhotoId);

    private static string FormatSeconds(int s) =>
        s < 60 ? $"{s}s" : s < 3600 ? $"{s / 60}m {s % 60}s" : $"{s / 3600}h {(s % 3600) / 60}m";
    private static string DateGroupLabel(DateTime date) => date.Date == DateTime.Today ? "Today" : date.Date == DateTime.Today.AddDays(-1) ? "Yesterday" : date.ToString("dddd, MMM d", System.Globalization.CultureInfo.InvariantCulture);

    private static string DurationLabel(CallHistoryDto h) =>
        h.DurationSeconds < 60 ? $"{h.DurationSeconds}s"
        : h.DurationSeconds < 3600 ? $"{h.DurationSeconds / 60}m {h.DurationSeconds % 60}s"
        : $"{h.DurationSeconds / 3600}h {(h.DurationSeconds % 3600) / 60}m";
}
