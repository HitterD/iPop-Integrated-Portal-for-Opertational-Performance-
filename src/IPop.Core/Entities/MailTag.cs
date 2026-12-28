namespace IPop.Core.Entities;

/// A subject tag such as [KPI]. OwnerUserId null = official (set by Admin, shown to everyone);
/// otherwise a personal tag only its owner sees. Chips and the list filter read the subject text; an official tag
/// picked from the Tag menu is also stored on the mail (<see cref="MailOfficialTag"/>).
public class MailTag
{
    public Guid Id { get; set; }
    public Guid? OwnerUserId { get; set; }
    public required string Name { get; set; }
    /// Upper-cased Name: the key a subject is matched against and the uniqueness key.
    public required string NormalizedName { get; set; }
    /// One of the fixed palette colours ("#RRGGBB").
    public required string Color { get; set; }
    /// What the tag means (official tags; shown under the subject in the reading pane).
    public string? Description { get; set; }
    public int SortOrder { get; set; }
    /// Off = the tag is no longer recognised or listed; old subjects simply stay plain text.
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
