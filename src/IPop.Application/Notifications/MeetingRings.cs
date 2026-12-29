namespace IPop.Application.Notifications;

/// One ring of a meeting that is going on: one person, 30 seconds (Calls & Meetings owns the rows).
/// <paramref name="EndReason"/>: joined | declined | replied | cancelled | removed. A missed ring need not be written down: it is over once
/// <paramref name="ExpiresAt"/> has passed, with no end and no reason ("expired" means the same).
public sealed record MeetingRing(Guid Id, Guid MeetingId, Guid UserId, string MeetingTitle, string RoomName, string FromName,
    DateTime StartedAt, DateTime ExpiresAt, DateTime? EndedAt = null, string? EndReason = null)
{
    public bool IsLive(DateTime now) => EndedAt is null && ExpiresAt > now;
    /// Over because the person or the meeting settled it, so no invitation toast has to follow. Missed: it follows.
    public bool IsSettled => EndReason is "joined" or "declined" or "replied" or "cancelled" or "removed";
}

/// Read side for the push worker, implemented by Calls & Meetings. Always the saved state, never a cache.
public interface IMeetingRings
{
    Task<MeetingRing?> GetAsync(Guid ringId, CancellationToken ct);
    /// The newest ring of this meeting for each of these people (none = left out).
    Task<IReadOnlyList<MeetingRing>> NewestAsync(Guid meetingId, IReadOnlyCollection<Guid> userIds, CancellationToken ct);
}

/// Decline from a push toast, implemented by Calls & Meetings: the same as POST meetings/{id}/ring/answer. The token is already
/// checked. May come twice, or up to two minutes after the ring ended: declining a ring past its ExpiresAt still answers the invitation, one
/// that was joined, cancelled or removed stays as it is.
public interface IMeetingRingAnswers
{
    Task DeclineAsync(Guid ringId, Guid userId, CancellationToken ct);
}
