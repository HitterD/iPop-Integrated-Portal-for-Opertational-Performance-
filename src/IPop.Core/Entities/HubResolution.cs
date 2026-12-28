namespace IPop.Core.Entities;

/// One point of a topic's resolution (BIGIS 68): a Decision, an Action item (PIC + due date, optionally a Projects
/// task) or a Note. Any member can add and edit points; every change is kept in <see cref="HubResolutionChange"/>.
public class HubResolutionPoint
{
    public Guid Id { get; set; }
    public Guid TopicId { get; set; }
    /// dec | act | note
    public required string Kind { get; set; }
    public required string Text { get; set; }
    /// Action items: who does it, by when.
    public Guid? PicUserId { get; set; }
    public DateTime? DueDate { get; set; }
    /// Action items: the Projects task made from it ("Create task").
    public Guid? TaskId { get; set; }
    public Guid? ProjectId { get; set; }
    /// The reply it came from ("Add to resolution" / the pinned answer).
    public Guid? SourcePostId { get; set; }
    public int Position { get; set; }
    public Guid CreatedById { get; set; }
    public DateTime CreatedAt { get; set; }
    public Guid UpdatedById { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
}

/// Resolution history: who changed what, when, and the point as it was before (to restore it).
public class HubResolutionChange
{
    public Guid Id { get; set; }
    public Guid TopicId { get; set; }
    public Guid PointId { get; set; }
    public Guid UserId { get; set; }
    public DateTime At { get; set; }
    /// added | edited | removed | restored | task
    public required string Action { get; set; }
    /// Readable sentence without the actor, e.g. "changed the due date of “Prepare SRV-APP-03”".
    public required string Summary { get; set; }
    /// The point before the change, as JSON (null for "added").
    public string? Before { get; set; }
}

/// "I agree with this resolution": information only, it never gates Mark as solved.
public class HubAgreement
{
    public Guid TopicId { get; set; }
    public Guid UserId { get; set; }
    public DateTime At { get; set; }
}
