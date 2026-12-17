using System.Globalization;

namespace IPop.Web.Models;

/// Wording for presence "leave" (#206, mockup 3C): "On leave · back Mon 21 Dec". The server sends the status only when the
/// person's leave type is shown to colleagues, so a UI never decides privacy here; it only words what it was given.
public static class LeaveLabel
{
    public const string Status = "leave";

    public static bool Is(string? status) => string.Equals(status, Status, StringComparison.OrdinalIgnoreCase);

    /// "Mon 21 Dec" from the server's "yyyy-MM-dd"; null when missing or in a shape we do not know (never throws).
    public static string? Day(string? backOn) =>
        DateOnly.TryParseExact(backOn, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("ddd d MMM", CultureInfo.InvariantCulture) : null;

    /// "On leave · back Mon 21 Dec", or just "On leave" without a back-on day.
    public static string Text(string? backOn) => Day(backOn) is { } d ? $"On leave · back {d}" : "On leave";
}
