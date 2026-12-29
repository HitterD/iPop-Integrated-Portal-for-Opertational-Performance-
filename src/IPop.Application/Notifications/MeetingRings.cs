namespace IPop.Application.Notifications;

/// One ring of a meeting that is going on: one person, 30 seconds (Calls & Meetings owns the rows).
/// <paramref name="EndReason"/>: joined | declined | expired | cancelled | removed; null while it rings.
public sealed record MeetingRing(Guid Id, Guid MeetingId, Guid UserId, string MeetingTitle, string RoomName, string FromName,
    DateTime StartedAt, DateTime ExpiresAt, DateTime? EndedAt = null, string? EndReason = null)
{
    public bool IsLive(DateTime now) => EndedAt is null && ExpiresAt > now;
    /// Over because the person or the meeting settled it, so no invitation toast has to follow. Expired = missed: it follows.
    public bool IsSettled => EndReason is "joined" or "declined" or "cancelled" or "removed";
}

/// Read side for the push worker, implemented by Calls & Meetings. Always the saved state, never a cache.
public interface IMeetingRings
{
    Task<MeetingRing?> GetAsync(Guid ringId, CancellationToken ct);
    /// The newest ring of this meeting for each of these people (none = left out).
    Task<IReadOnlyList<MeetingRing>> NewestAsync(Guid meetingId, IReadOnlyCollection<Guid> userIds, CancellationToken ct);
}

/// Decline from a push toast, implemented by Calls & Meetings: the same as POST meetings/{id}/ring/answer. The token is already
/// checked. May come twice, or up to two minutes after the ring ended: declining an expired ring still answers the invitation, one
/// that was joined, cancelled or removed stays as it is.
public interface IMeetingRingAnswers
{
    Task DeclineAsync(Guid ringId, Guid userId, CancellationToken ct);
}
