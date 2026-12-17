using IPop.Core.Presence;
using IPop.Infrastructure.Calendar;

namespace IPop.Infrastructure.Chat;

/// Chat side of presence "leave" (#206 part 2, mockup 3C): the leave overlay on a status Chat already computed, plus the
/// back-on day as the "yyyy-MM-dd" text the DTOs carry. One <see cref="ICalendarLeaveService.GetEveryoneOnLeaveAsync"/> read
/// (cached 60 s) serves a whole room list, member list or People page, never a query per person. Privacy stays in
/// <see cref="LeaveStatus.ShowsOnLeave"/>: a hidden-label or Private event never produces "leave" or a back-on day here.
public static class ChatLeave
{
    private static readonly IReadOnlyDictionary<Guid, LeaveStatus> Nobody = new Dictionary<Guid, LeaveStatus>();

    public static async Task<IReadOnlyDictionary<Guid, LeaveStatus>> EveryoneAsync(ICalendarLeaveService? leave, CancellationToken ct) =>
        leave is null ? Nobody : await leave.GetEveryoneOnLeaveAsync(ct);

    /// The wire format of a back-on day; null when none.
    public static string? Day(DateOnly? day) => day?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <paramref name="status"/> with "leave" laid over it when the person is on leave today (leave beats on, away, busy and
    /// off alike), and the back-on day only then. A null status stays null unless leave applies.
    public static (string? Status, string? BackOn) Overlay(string? status, Guid userId, IReadOnlyDictionary<Guid, LeaveStatus> everyone) =>
        everyone.TryGetValue(userId, out var s) && s.ShowsOnLeave ? (PresenceStatus.Leave, Day(s.BackOn)) : (status, null);
}
