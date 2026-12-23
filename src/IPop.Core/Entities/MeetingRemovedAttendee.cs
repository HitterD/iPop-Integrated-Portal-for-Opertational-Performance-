namespace IPop.Core.Entities;

/// Someone the organizer took off a hall-room meeting: they may not enter it any more, not even with the right passcode
/// (the invitation they still remember has it). The row goes when they are invited again.
public class MeetingRemovedAttendee
{
    public Guid MeetingId { get; set; }
    public Guid UserId { get; set; }
    public DateTime RemovedAt { get; set; }
}
