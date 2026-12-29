namespace IPop.Core.Entities;

/// A coming event of a chat group that someone lost by leaving the group (or being removed from it): their place in it, kept
/// so it comes back when they are in the group again. Only for people who were in the event because of the group.
public class MeetingWithdrawnAttendee
{
    public Guid MeetingId { get; set; }
    public Guid UserId { get; set; }
    public bool Required { get; set; }
    public string RsvpStatus { get; set; } = "pending";
    public string? Note { get; set; }
    public DateTime? RespondedAt { get; set; }
    public Guid? RespondedById { get; set; }
    /// The time they answered for: after a move the answer is asked again, as for everyone else.
    public DateTime StartAt { get; set; }
    public DateTime EndAt { get; set; }
    public DateTime WithdrawnAt { get; set; }
}
