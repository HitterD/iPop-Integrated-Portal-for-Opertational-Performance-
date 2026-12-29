namespace IPop.Core.Entities;

/// One person rung into a meeting that is running (about 30 seconds). The row lets a tab that opens later show the card, an
/// answer on one device close the others, and keeps someone from being rung again and again. Deleted after a day.
public class MeetingRingRow
{
    public Guid Id { get; set; }
    public Guid MeetingId { get; set; }
    public Guid UserId { get; set; }
    public Guid InvitedById { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? EndedAt { get; set; }
    /// joined | declined. A missed ring just expires.
    public string? EndReason { get; set; }
}
