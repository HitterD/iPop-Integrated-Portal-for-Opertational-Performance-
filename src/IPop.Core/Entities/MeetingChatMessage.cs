namespace IPop.Core.Entities;

/// A line of in-meeting chat in a hall room (meeting rooms v2 §3). Kept until 30 days after the booking ended
/// (MeetingChatCleanup), recorded or not; its pictures are <see cref="MeetingChatImage"/> rows.
public class MeetingChatMessage
{
    public Guid Id { get; set; }
    /// The booking (Meeting) running in the room when it was sent.
    public Guid MeetingId { get; set; }
    public required string RoomKey { get; set; }
    /// Guid.Empty for system lines.
    public Guid UserId { get; set; }
    /// "text" | "system" (recording started/stopped).
    public required string Kind { get; set; }
    public required string Text { get; set; }
    public DateTime SentAt { get; set; }
    /// The server recording running when it was sent, with the second of the video it belongs to.
    public Guid? RecordingId { get; set; }
    public int? OffsetSeconds { get; set; }
    /// Deleted by its sender or the organizer: the line stays as "Message deleted", its text and pictures are gone.
    public DateTime? DeletedAt { get; set; }
    /// Not cleaned up before this moment. Set by the migration on chat of recorded meetings that existed before the
    /// 30-day rule, so the release itself deletes nothing.
    public DateTime? KeepUntil { get; set; }
}
